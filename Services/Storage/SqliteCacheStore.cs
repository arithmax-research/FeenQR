#nullable enable

using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace QuantResearchAgent.Services.Storage;

public sealed record CacheStoreStats(
    int EntryCount,
    long TotalBytes,
    bool IsSqliteBacked,
    int RecoveryCount,
    string DbPath);

/// <summary>
/// Ephemeral SQLite WAL cache modeled on Fincept's CacheDatabase.h:
/// - Isolated cache.db with WAL + synchronous=NORMAL
/// - PRAGMA user_version + column schema verification
/// - Self-heals ONCE on SQLITE_CORRUPT / SQLITE_NOTADB / unknown future schema
/// - Never deletes on BUSY / LOCKED / PERM / READONLY / FULL
/// - Byte-budgeted LRU eviction + clean shutdown checkpoint
/// - Transparently degrades to in-memory LRU if native libsqlite3 is unavailable
/// </summary>
public sealed class SqliteCacheStore : IDisposable
{
    public const int CurrentSchemaVersion = 1;

    private const int SQLITE_OK = 0;
    private const int SQLITE_PERM = 3;
    private const int SQLITE_BUSY = 5;
    private const int SQLITE_LOCKED = 6;
    private const int SQLITE_READONLY = 8;
    private const int SQLITE_CORRUPT = 11;
    private const int SQLITE_FULL = 13;
    private const int SQLITE_CANTOPEN = 14;
    private const int SQLITE_NOTADB = 26;
    private const int SQLITE_ROW = 100;
    private const int SQLITE_DONE = 101;
    private const int SQLITE_OPEN_READWRITE = 0x00000002;
    private const int SQLITE_OPEN_CREATE = 0x00000004;

    private readonly object _sync = new();
    private readonly long _maxBytes;
    private readonly ILogger<SqliteCacheStore>? _logger;
    private readonly TimeProvider _time;
    private readonly string _dbPath;
    private readonly SqliteNative? _sqlite;

    private IntPtr _db;
    private volatile bool _open;
    private bool _disposed;

    // Fallback in-memory LRU when native SQLite isn't present
    private readonly Dictionary<string, MemEntry> _mem = new(StringComparer.Ordinal);
    private long _memTotalBytes;

    private sealed record MemEntry(string ValueJson, int SchemaVersion, long StoredAtMs, long ExpiresAtMs, long LastAccessMs, long SizeBytes);

    public SqliteCacheStore(
        string? dbPath = null,
        long maxBytes = 128L * 1024 * 1024,
        ILogger<SqliteCacheStore>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _maxBytes = Math.Max(1024, maxBytes);
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _dbPath = !string.IsNullOrWhiteSpace(dbPath)
            ? dbPath
            : Environment.GetEnvironmentVariable("FEENQR_CACHE_DB")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "logs", "feenqr-store", "cache.db");

        _sqlite = SqliteNative.TryCreate();
        if (_sqlite != null)
        {
            InitializeSqlite();
        }
        else
        {
            _open = true;
            _logger?.LogWarning("libsqlite3 native library not found; SqliteCacheStore using in-memory LRU fallback.");
        }
    }

    public bool IsSqliteBacked => _sqlite != null && _db != IntPtr.Zero;
    public int RecoveryCount { get; private set; }
    public string DbPath => _dbPath;

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private void InitializeSqlite()
    {
        lock (_sync)
        {
            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (TryOpenAndVerify(allowRecover: true))
            {
                _open = true;
                return;
            }

            // Fallback to memory if SQLite open failed permanently (e.g. disk full / permissions)
            CloseHandleUnsafe();
            _open = true;
        }
    }

    private bool TryOpenAndVerify(bool allowRecover)
    {
        var pathBytes = Encoding.UTF8.GetBytes(_dbPath + '\0');
        int rc = _sqlite!.OpenV2(pathBytes, out _db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, IntPtr.Zero);
        if (rc != SQLITE_OK || _db == IntPtr.Zero)
        {
            if (allowRecover && IsCorruptionCode(rc))
            {
                RecoverFilesUnsafe();
                return TryOpenAndVerify(allowRecover: false);
            }
            _logger?.LogWarning("SqliteCacheStore failed to open {Path}: rc={Rc}", _dbPath, rc);
            return false;
        }

        _sqlite.BusyTimeout(_db, 3000);

        rc = ExecUnsafe(
            "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;",
            out var errMsg);
        if (rc != SQLITE_OK)
        {
            if (allowRecover && IsCorruptionCode(rc))
            {
                _logger?.LogWarning("SqliteCacheStore corrupt during PRAGMA setup ({Msg}); recovering once.", errMsg);
                RecoverFilesUnsafe();
                return TryOpenAndVerify(allowRecover: false);
            }
            if (!IsTransientOrQuotaError(rc))
            {
                _logger?.LogWarning("SqliteCacheStore PRAGMA error rc={Rc}: {Msg}", rc, errMsg);
            }
            return false;
        }

        // Verify user_version
        if (!TryReadInt64Unsafe("PRAGMA user_version;", out long userVersion, out rc))
        {
            if (allowRecover && IsCorruptionCode(rc))
            {
                RecoverFilesUnsafe();
                return TryOpenAndVerify(allowRecover: false);
            }
            return false;
        }

        if (userVersion > CurrentSchemaVersion)
        {
            if (allowRecover)
            {
                _logger?.LogWarning(
                    "SqliteCacheStore unknown future user_version={Ver} > {Current}; recreating cache.",
                    userVersion, CurrentSchemaVersion);
                RecoverFilesUnsafe();
                return TryOpenAndVerify(allowRecover: false);
            }
            return false;
        }

        // Create schema if version == 0 or verify columns if existing
        if (userVersion == 0)
        {
            if (!CreateSchemaUnsafe(out rc))
            {
                if (allowRecover && IsCorruptionCode(rc))
                {
                    RecoverFilesUnsafe();
                    return TryOpenAndVerify(allowRecover: false);
                }
                return false;
            }
        }
        else
        {
            if (!VerifyColumnsUnsafe(out rc))
            {
                if (allowRecover && (rc == SQLITE_OK || IsCorruptionCode(rc)))
                {
                    _logger?.LogWarning("SqliteCacheStore schema mismatch; recreating cache.");
                    RecoverFilesUnsafe();
                    return TryOpenAndVerify(allowRecover: false);
                }
                return false;
            }
        }

        return true;
    }

    private bool CreateSchemaUnsafe(out int rc)
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS cache_entries (
                key TEXT PRIMARY KEY,
                value_json TEXT NOT NULL,
                schema_version INTEGER NOT NULL DEFAULT 1,
                stored_at_ms INTEGER NOT NULL,
                expires_at_ms INTEGER NOT NULL,
                last_access_ms INTEGER NOT NULL,
                size_bytes INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_cache_expires ON cache_entries(expires_at_ms);
            CREATE INDEX IF NOT EXISTS idx_cache_lru ON cache_entries(last_access_ms);
            PRAGMA user_version = 1;
            """;
        rc = ExecUnsafe(sql, out var err);
        if (rc != SQLITE_OK)
        {
            _logger?.LogWarning("SqliteCacheStore schema creation failed rc={Rc}: {Err}", rc, err);
            return false;
        }
        return true;
    }

    private bool VerifyColumnsUnsafe(out int rc)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "key", "value_json", "schema_version", "stored_at_ms", "expires_at_ms", "last_access_ms", "size_bytes"
        };
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!TryPrepareUnsafe("PRAGMA table_info(cache_entries);", out var stmt, out rc))
            return false;

        try
        {
            while (true)
            {
                int step = _sqlite!.Step(stmt);
                if (step == SQLITE_ROW)
                {
                    var name = ReadTextUnsafe(stmt, 1);
                    if (!string.IsNullOrEmpty(name)) found.Add(name);
                }
                else if (step == SQLITE_DONE)
                {
                    break;
                }
                else
                {
                    rc = step;
                    return false;
                }
            }
            rc = SQLITE_OK;
            return expected.IsSubsetOf(found);
        }
        finally
        {
            _sqlite!.FinalizeStmt(stmt);
        }
    }

    private void RecoverFilesUnsafe()
    {
        CloseHandleUnsafe();
        TryDeleteFile(_dbPath);
        TryDeleteFile(_dbPath + "-wal");
        TryDeleteFile(_dbPath + "-shm");
        RecoveryCount++;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private static bool IsCorruptionCode(int rc) => rc == SQLITE_CORRUPT || rc == SQLITE_NOTADB;

    private static bool IsTransientOrQuotaError(int rc) =>
        rc is SQLITE_BUSY or SQLITE_LOCKED or SQLITE_PERM or SQLITE_READONLY or SQLITE_FULL or SQLITE_CANTOPEN;

    public bool TryGet(string key, int expectedSchemaVersion, out string valueJson, out long ageMs, bool allowStale = false)
    {
        valueJson = string.Empty;
        ageMs = 0;
        if (string.IsNullOrEmpty(key) || !_open) return false;

        lock (_sync)
        {
            if (!_open) return false;
            long now = NowMs();

            if (IsSqliteBacked)
            {
                if (!TryPrepareUnsafe(
                        "SELECT value_json, schema_version, stored_at_ms, expires_at_ms FROM cache_entries WHERE key = ?1 LIMIT 1;",
                        out var stmt, out _))
                {
                    return false;
                }

                bool found = false;
                int schemaVer = 0;
                long storedAt = 0;
                long expiresAt = 0;
                string? raw = null;

                try
                {
                    BindTextUnsafe(stmt, 1, key);
                    if (_sqlite!.Step(stmt) == SQLITE_ROW)
                    {
                        found = true;
                        raw = ReadTextUnsafe(stmt, 0);
                        schemaVer = (int)_sqlite.ColumnInt64(stmt, 1);
                        storedAt = _sqlite.ColumnInt64(stmt, 2);
                        expiresAt = _sqlite.ColumnInt64(stmt, 3);
                    }
                }
                finally
                {
                    _sqlite!.FinalizeStmt(stmt);
                }

                if (!found || raw == null) return false;
                if (schemaVer != expectedSchemaVersion) return false;
                if (!allowStale && expiresAt <= now) return false;

                ageMs = Math.Max(0, now - storedAt);
                valueJson = raw;

                // Touch LRU timestamp
                if (TryPrepareUnsafe("UPDATE cache_entries SET last_access_ms = ?1 WHERE key = ?2;", out var touchStmt, out _))
                {
                    try
                    {
                        _sqlite!.BindInt64(touchStmt, 1, now);
                        BindTextUnsafe(touchStmt, 2, key);
                        _sqlite.Step(touchStmt);
                    }
                    finally
                    {
                        _sqlite!.FinalizeStmt(touchStmt);
                    }
                }
                return true;
            }
            else
            {
                if (!_mem.TryGetValue(key, out var entry)) return false;
                if (entry.SchemaVersion != expectedSchemaVersion) return false;
                if (!allowStale && entry.ExpiresAtMs <= now) return false;

                ageMs = Math.Max(0, now - entry.StoredAtMs);
                valueJson = entry.ValueJson;
                _mem[key] = entry with { LastAccessMs = now };
                return true;
            }
        }
    }

    public void Set(string key, string valueJson, TimeSpan ttl, int schemaVersion = 1)
    {
        if (string.IsNullOrEmpty(key) || valueJson == null || !_open) return;

        lock (_sync)
        {
            if (!_open) return;
            long now = NowMs();
            long expiresAt = now + Math.Max(1, (long)ttl.TotalMilliseconds);
            long sizeBytes = Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(valueJson);

            if (IsSqliteBacked)
            {
                if (!TryPrepareUnsafe(
                        """
                        INSERT INTO cache_entries (key, value_json, schema_version, stored_at_ms, expires_at_ms, last_access_ms, size_bytes)
                        VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)
                        ON CONFLICT(key) DO UPDATE SET
                            value_json = excluded.value_json,
                            schema_version = excluded.schema_version,
                            stored_at_ms = excluded.stored_at_ms,
                            expires_at_ms = excluded.expires_at_ms,
                            last_access_ms = excluded.last_access_ms,
                            size_bytes = excluded.size_bytes;
                        """,
                        out var stmt, out _))
                {
                    return;
                }

                try
                {
                    BindTextUnsafe(stmt, 1, key);
                    BindTextUnsafe(stmt, 2, valueJson);
                    _sqlite!.BindInt64(stmt, 3, schemaVersion);
                    _sqlite.BindInt64(stmt, 4, now);
                    _sqlite.BindInt64(stmt, 5, expiresAt);
                    _sqlite.BindInt64(stmt, 6, now);
                    _sqlite.BindInt64(stmt, 7, sizeBytes);
                    _sqlite.Step(stmt);
                }
                finally
                {
                    _sqlite!.FinalizeStmt(stmt);
                }

                EvictLruIfNeededSqliteUnsafe();
            }
            else
            {
                if (_mem.TryGetValue(key, out var existing))
                {
                    _memTotalBytes -= existing.SizeBytes;
                }
                _mem[key] = new MemEntry(valueJson, schemaVersion, now, expiresAt, now, sizeBytes);
                _memTotalBytes += sizeBytes;
                EvictLruIfNeededMemUnsafe();
            }
        }
    }

    private void EvictLruIfNeededSqliteUnsafe()
    {
        if (!TryReadInt64Unsafe("SELECT COALESCE(SUM(size_bytes), 0) FROM cache_entries;", out long totalBytes, out _))
            return;

        if (totalBytes <= _maxBytes) return;

        long toFree = totalBytes - _maxBytes;
        var victimKeys = new List<string>();
        if (TryPrepareUnsafe("SELECT key, size_bytes FROM cache_entries ORDER BY last_access_ms ASC;", out var stmt, out _))
        {
            try
            {
                long freed = 0;
                while (freed < toFree && _sqlite!.Step(stmt) == SQLITE_ROW)
                {
                    var k = ReadTextUnsafe(stmt, 0);
                    long sz = _sqlite.ColumnInt64(stmt, 1);
                    if (!string.IsNullOrEmpty(k))
                    {
                        victimKeys.Add(k);
                        freed += Math.Max(1, sz);
                    }
                }
            }
            finally
            {
                _sqlite!.FinalizeStmt(stmt);
            }
        }

        foreach (var vk in victimKeys)
        {
            if (TryPrepareUnsafe("DELETE FROM cache_entries WHERE key = ?1;", out var delStmt, out _))
            {
                try
                {
                    BindTextUnsafe(delStmt, 1, vk);
                    _sqlite!.Step(delStmt);
                }
                finally
                {
                    _sqlite!.FinalizeStmt(delStmt);
                }
            }
        }
    }

    private void EvictLruIfNeededMemUnsafe()
    {
        if (_memTotalBytes <= _maxBytes) return;
        var victims = _mem.OrderBy(kv => kv.Value.LastAccessMs).Select(kv => kv.Key).ToList();
        foreach (var k in victims)
        {
            if (_memTotalBytes <= _maxBytes) break;
            if (_mem.Remove(k, out var e))
            {
                _memTotalBytes -= e.SizeBytes;
            }
        }
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrEmpty(key) || !_open) return false;
        lock (_sync)
        {
            if (!_open) return false;
            if (IsSqliteBacked)
            {
                if (!TryPrepareUnsafe("DELETE FROM cache_entries WHERE key = ?1;", out var stmt, out _))
                    return false;
                try
                {
                    BindTextUnsafe(stmt, 1, key);
                    return _sqlite!.Step(stmt) == SQLITE_DONE;
                }
                finally
                {
                    _sqlite!.FinalizeStmt(stmt);
                }
            }
            if (_mem.Remove(key, out var e))
            {
                _memTotalBytes -= e.SizeBytes;
                return true;
            }
            return false;
        }
    }

    public int PurgeExpired()
    {
        if (!_open) return 0;
        lock (_sync)
        {
            if (!_open) return 0;
            long now = NowMs();
            if (IsSqliteBacked)
            {
                TryReadInt64Unsafe("SELECT COUNT(*) FROM cache_entries;", out long before, out _);
                if (TryPrepareUnsafe("DELETE FROM cache_entries WHERE expires_at_ms <= ?1;", out var stmt, out _))
                {
                    try
                    {
                        _sqlite!.BindInt64(stmt, 1, now);
                        _sqlite.Step(stmt);
                    }
                    finally
                    {
                        _sqlite!.FinalizeStmt(stmt);
                    }
                }
                TryReadInt64Unsafe("SELECT COUNT(*) FROM cache_entries;", out long after, out _);
                return (int)Math.Max(0, before - after);
            }
            var expired = _mem.Where(kv => kv.Value.ExpiresAtMs <= now).Select(kv => kv.Key).ToList();
            foreach (var k in expired)
            {
                if (_mem.Remove(k, out var e)) _memTotalBytes -= e.SizeBytes;
            }
            return expired.Count;
        }
    }

    public CacheStoreStats GetStats()
    {
        lock (_sync)
        {
            if (IsSqliteBacked && _open)
            {
                TryReadInt64Unsafe("SELECT COUNT(*) FROM cache_entries;", out long cnt, out _);
                TryReadInt64Unsafe("SELECT COALESCE(SUM(size_bytes), 0) FROM cache_entries;", out long total, out _);
                return new CacheStoreStats((int)cnt, total, true, RecoveryCount, _dbPath);
            }
            return new CacheStoreStats(_mem.Count, _memTotalBytes, false, RecoveryCount, _dbPath);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _open = false;

            if (_db != IntPtr.Zero && _sqlite != null)
            {
                ExecUnsafe("PRAGMA optimize; PRAGMA wal_checkpoint(TRUNCATE);", out _);
                CloseHandleUnsafe();
            }
        }
    }

    private void CloseHandleUnsafe()
    {
        if (_db != IntPtr.Zero && _sqlite != null)
        {
            try { _sqlite.CloseV2(_db); } catch { }
            _db = IntPtr.Zero;
        }
    }

    private int ExecUnsafe(string sql, out string? error)
    {
        error = null;
        if (_db == IntPtr.Zero || _sqlite == null) return SQLITE_CANTOPEN;
        var bytes = Encoding.UTF8.GetBytes(sql + '\0');
        int rc = _sqlite.Exec(_db, bytes, IntPtr.Zero, IntPtr.Zero, out var errPtr);
        if (errPtr != IntPtr.Zero)
        {
            error = Marshal.PtrToStringUTF8(errPtr);
            _sqlite.Free(errPtr);
        }
        return rc;
    }

    private bool TryPrepareUnsafe(string sql, out IntPtr stmt, out int rc)
    {
        stmt = IntPtr.Zero;
        if (_db == IntPtr.Zero || _sqlite == null)
        {
            rc = SQLITE_CANTOPEN;
            return false;
        }
        var bytes = Encoding.UTF8.GetBytes(sql);
        rc = _sqlite.PrepareV2(_db, bytes, bytes.Length, out stmt, out _);
        return rc == SQLITE_OK && stmt != IntPtr.Zero;
    }

    private bool TryReadInt64Unsafe(string sql, out long value, out int rc)
    {
        value = 0;
        if (!TryPrepareUnsafe(sql, out var stmt, out rc)) return false;
        try
        {
            int step = _sqlite!.Step(stmt);
            if (step == SQLITE_ROW)
            {
                value = _sqlite.ColumnInt64(stmt, 0);
                rc = SQLITE_OK;
                return true;
            }
            rc = step;
            return false;
        }
        finally
        {
            _sqlite!.FinalizeStmt(stmt);
        }
    }

    private void BindTextUnsafe(IntPtr stmt, int idx, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        _sqlite!.BindText(stmt, idx, bytes, bytes.Length, new IntPtr(-1));
    }

    private string? ReadTextUnsafe(IntPtr stmt, int col)
    {
        var ptr = _sqlite!.ColumnText(stmt, col);
        if (ptr == IntPtr.Zero) return null;
        int len = _sqlite.ColumnBytes(stmt, col);
        return len == 0 ? string.Empty : Marshal.PtrToStringUTF8(ptr, len);
    }

    private sealed class SqliteNative
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int OpenV2Delegate(byte[] filename, out IntPtr ppDb, int flags, IntPtr zVfs);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int CloseV2Delegate(IntPtr db);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int BusyTimeoutDelegate(IntPtr db, int ms);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int ExecDelegate(IntPtr db, byte[] sql, IntPtr cb, IntPtr arg, out IntPtr errmsg);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void FreeDelegate(IntPtr ptr);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int PrepareV2Delegate(IntPtr db, byte[] zSql, int nByte, out IntPtr ppStmt, out IntPtr pzTail);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int StepDelegate(IntPtr stmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int FinalizeDelegate(IntPtr stmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int BindTextDelegate(IntPtr stmt, int idx, byte[] val, int nBytes, IntPtr destructor);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int BindInt64Delegate(IntPtr stmt, int idx, long val);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr ColumnTextDelegate(IntPtr stmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int ColumnBytesDelegate(IntPtr stmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate long ColumnInt64Delegate(IntPtr stmt, int iCol);

        public OpenV2Delegate OpenV2 { get; }
        public CloseV2Delegate CloseV2 { get; }
        public BusyTimeoutDelegate BusyTimeout { get; }
        public ExecDelegate Exec { get; }
        public FreeDelegate Free { get; }
        public PrepareV2Delegate PrepareV2 { get; }
        public StepDelegate Step { get; }
        public FinalizeDelegate FinalizeStmt { get; }
        public BindTextDelegate BindText { get; }
        public BindInt64Delegate BindInt64 { get; }
        public ColumnTextDelegate ColumnText { get; }
        public ColumnBytesDelegate ColumnBytes { get; }
        public ColumnInt64Delegate ColumnInt64 { get; }

        private SqliteNative(IntPtr lib)
        {
            OpenV2 = Load<OpenV2Delegate>(lib, "sqlite3_open_v2");
            CloseV2 = Load<CloseV2Delegate>(lib, "sqlite3_close_v2");
            BusyTimeout = Load<BusyTimeoutDelegate>(lib, "sqlite3_busy_timeout");
            Exec = Load<ExecDelegate>(lib, "sqlite3_exec");
            Free = Load<FreeDelegate>(lib, "sqlite3_free");
            PrepareV2 = Load<PrepareV2Delegate>(lib, "sqlite3_prepare_v2");
            Step = Load<StepDelegate>(lib, "sqlite3_step");
            FinalizeStmt = Load<FinalizeDelegate>(lib, "sqlite3_finalize");
            BindText = Load<BindTextDelegate>(lib, "sqlite3_bind_text");
            BindInt64 = Load<BindInt64Delegate>(lib, "sqlite3_bind_int64");
            ColumnText = Load<ColumnTextDelegate>(lib, "sqlite3_column_text");
            ColumnBytes = Load<ColumnBytesDelegate>(lib, "sqlite3_column_bytes");
            ColumnInt64 = Load<ColumnInt64Delegate>(lib, "sqlite3_column_int64");
        }

        private static T Load<T>(IntPtr lib, string symbol) where T : Delegate
        {
            var addr = NativeLibrary.GetExport(lib, symbol);
            return Marshal.GetDelegateForFunctionPointer<T>(addr);
        }

        public static SqliteNative? TryCreate()
        {
            string[] candidates =
            [
                "libsqlite3.so.0",
                "libsqlite3.so",
                "sqlite3",
                "libsqlite3.dylib",
                "e_sqlite3"
            ];

            foreach (var name in candidates)
            {
                if (NativeLibrary.TryLoad(name, out var handle))
                {
                    try
                    {
                        return new SqliteNative(handle);
                    }
                    catch
                    {
                        // Try next candidate
                    }
                }
            }
            return null;
        }
    }
}
