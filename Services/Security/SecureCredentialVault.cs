#nullable enable

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace QuantResearchAgent.Services.Security;

public enum SecretReadStatus
{
    Found,
    NotFound,
    Error
}

public enum SecretErrorKind
{
    None,
    StoreClosed,
    Busy,
    Io,
    KeyUnavailable,
    Corrupt
}

public enum KeyPresence
{
    NotNeeded,
    Ready,
    Partial,
    Missing,
    Unknown,
    Unreadable
}

public sealed record SecretReadResult(
    SecretReadStatus Status,
    string? Value,
    SecretErrorKind ErrorKind = SecretErrorKind.None,
    string? ErrorMessage = null);

/// <summary>
/// Envelope-encrypted credential vault modeled on Fincept's SecureStorage.h + SecretRead.h:
/// - Random 256-bit DEK wrapped by PBKDF2-derived KEK using AES-256-GCM
/// - Each secret encrypted with its own 96-bit nonce + 128-bit GCM authentication tag
/// - Tri-state SecretReadResult (Found | NotFound | Error) so transient/key errors never collapse into NotFound
/// - DEK safety invariant (decide_dek): only mints a new DEK when the vault file does not exist;
///   refuses to overwrite an unreadable or wrong-key vault
/// - StoreVerified reads back and compares after atomic file swap
/// - Monotonic Generation counter for downstream runner env-cache invalidation
/// </summary>
public sealed class SecureCredentialVault
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;
    private const int SaltBytes = 16;
    private const int Pbkdf2Iterations = 100_000;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _sync = new();
    private readonly string _vaultPath;
    private readonly string _passphrase;
    private readonly ILogger<SecureCredentialVault>? _logger;

    private VaultEnvelope? _envelope;
    private byte[]? _dek;
    private SecretErrorKind _vaultError = SecretErrorKind.None;
    private string? _vaultErrorMessage;
    private long _generation;

    private sealed class VaultEnvelope
    {
        public int Version { get; set; } = 1;
        public string KdfSaltB64 { get; set; } = string.Empty;
        public string WrappedDekNonceB64 { get; set; } = string.Empty;
        public string WrappedDekTagB64 { get; set; } = string.Empty;
        public string WrappedDekCipherB64 { get; set; } = string.Empty;
        public Dictionary<string, EncryptedEntry> Entries { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class EncryptedEntry
    {
        public string NonceB64 { get; set; } = string.Empty;
        public string TagB64 { get; set; } = string.Empty;
        public string CipherB64 { get; set; } = string.Empty;
        public DateTimeOffset UpdatedUtc { get; set; }
    }

    public SecureCredentialVault(
        string? vaultPath = null,
        string? passphrase = null,
        ILogger<SecureCredentialVault>? logger = null)
    {
        _logger = logger;
        _vaultPath = !string.IsNullOrWhiteSpace(vaultPath)
            ? vaultPath
            : Environment.GetEnvironmentVariable("FEENQR_VAULT_PATH")
                ?? Path.Combine(Directory.GetCurrentDirectory(), "logs", "feenqr-store", "vault.enc.json");

        _passphrase = ResolvePassphrase(passphrase);
        LoadOrInitialize();
    }

    public long Generation
    {
        get { lock (_sync) return _generation; }
    }

    public string VaultPath => _vaultPath;
    public bool IsHealthy { get { lock (_sync) return _vaultError == SecretErrorKind.None && _dek != null; } }

    private static string ResolvePassphrase(string? explicitPassphrase)
    {
        if (!string.IsNullOrEmpty(explicitPassphrase)) return explicitPassphrase;
        var env = Environment.GetEnvironmentVariable("FEENQR_VAULT_PASSPHRASE");
        if (!string.IsNullOrEmpty(env)) return env;

        string machineId = string.Empty;
        try
        {
            if (File.Exists("/etc/machine-id"))
                machineId = File.ReadAllText("/etc/machine-id").Trim();
        }
        catch { }

        return $"feenqr-local-kek:{machineId}:{Environment.MachineName}:{Environment.UserName}";
    }

    private void LoadOrInitialize()
    {
        lock (_sync)
        {
            // DEK safety invariant (decide_dek): only mint a new DEK when the vault file truly does not exist.
            if (!File.Exists(_vaultPath))
            {
                _dek = RandomNumberGenerator.GetBytes(KeyBytes);
                var salt = RandomNumberGenerator.GetBytes(SaltBytes);
                var kek = DeriveKek(_passphrase, salt);
                try
                {
                    var (nonce, tag, cipher) = EncryptGcm(kek, _dek);
                    _envelope = new VaultEnvelope
                    {
                        Version = 1,
                        KdfSaltB64 = Convert.ToBase64String(salt),
                        WrappedDekNonceB64 = Convert.ToBase64String(nonce),
                        WrappedDekTagB64 = Convert.ToBase64String(tag),
                        WrappedDekCipherB64 = Convert.ToBase64String(cipher),
                    };
                    _vaultError = SecretErrorKind.None;
                    _vaultErrorMessage = null;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(kek);
                }
                return;
            }

            try
            {
                var json = File.ReadAllText(_vaultPath, Encoding.UTF8);
                var env = JsonSerializer.Deserialize<VaultEnvelope>(json, JsonOpts);
                if (env == null || string.IsNullOrEmpty(env.KdfSaltB64) || string.IsNullOrEmpty(env.WrappedDekCipherB64))
                {
                    _vaultError = SecretErrorKind.Corrupt;
                    _vaultErrorMessage = "Vault envelope is malformed.";
                    return;
                }

                var salt = Convert.FromBase64String(env.KdfSaltB64);
                var nonce = Convert.FromBase64String(env.WrappedDekNonceB64);
                var tag = Convert.FromBase64String(env.WrappedDekTagB64);
                var cipher = Convert.FromBase64String(env.WrappedDekCipherB64);
                var kek = DeriveKek(_passphrase, salt);

                try
                {
                    _dek = DecryptGcm(kek, nonce, tag, cipher);
                    _envelope = env;
                    _vaultError = SecretErrorKind.None;
                    _vaultErrorMessage = null;
                }
                catch (CryptographicException)
                {
                    _dek = null;
                    _envelope = null;
                    _vaultError = SecretErrorKind.KeyUnavailable;
                    _vaultErrorMessage = "Unable to unwrap vault DEK (wrong passphrase or machine key mismatch).";
                    _logger?.LogError("SecureCredentialVault DEK unwrap failed at {Path}; refusing to overwrite.", _vaultPath);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(kek);
                }
            }
            catch (IOException ex)
            {
                _dek = null;
                _envelope = null;
                _vaultError = SecretErrorKind.Io;
                _vaultErrorMessage = ex.Message;
            }
            catch (JsonException ex)
            {
                _dek = null;
                _envelope = null;
                _vaultError = SecretErrorKind.Corrupt;
                _vaultErrorMessage = ex.Message;
            }
            catch (FormatException ex)
            {
                _dek = null;
                _envelope = null;
                _vaultError = SecretErrorKind.Corrupt;
                _vaultErrorMessage = ex.Message;
            }
        }
    }

    public SecretReadResult Read(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new SecretReadResult(SecretReadStatus.NotFound, null);

        lock (_sync)
        {
            if (_vaultError != SecretErrorKind.None || _dek == null || _envelope == null)
            {
                return new SecretReadResult(
                    SecretReadStatus.Error,
                    null,
                    _vaultError == SecretErrorKind.None ? SecretErrorKind.StoreClosed : _vaultError,
                    _vaultErrorMessage ?? "Vault unavailable");
            }

            if (!_envelope.Entries.TryGetValue(key, out var entry))
                return new SecretReadResult(SecretReadStatus.NotFound, null);

            try
            {
                var nonce = Convert.FromBase64String(entry.NonceB64);
                var tag = Convert.FromBase64String(entry.TagB64);
                var cipher = Convert.FromBase64String(entry.CipherB64);
                var plainBytes = DecryptGcm(_dek, nonce, tag, cipher);
                return new SecretReadResult(SecretReadStatus.Found, Encoding.UTF8.GetString(plainBytes));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return new SecretReadResult(SecretReadStatus.Error, null, SecretErrorKind.Corrupt, ex.Message);
            }
        }
    }

    public bool StoreVerified(string key, string plaintext, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(key))
        {
            error = "Secret key cannot be empty.";
            return false;
        }

        lock (_sync)
        {
            if (_vaultError != SecretErrorKind.None || _dek == null || _envelope == null)
            {
                error = _vaultErrorMessage ?? "Vault is unreadable; refusing to overwrite.";
                return false;
            }

            try
            {
                var plainBytes = Encoding.UTF8.GetBytes(plaintext ?? string.Empty);
                var (nonce, tag, cipher) = EncryptGcm(_dek, plainBytes);
                _envelope.Entries[key] = new EncryptedEntry
                {
                    NonceB64 = Convert.ToBase64String(nonce),
                    TagB64 = Convert.ToBase64String(tag),
                    CipherB64 = Convert.ToBase64String(cipher),
                    UpdatedUtc = DateTimeOffset.UtcNow,
                };

                PersistEnvelopeAtomicUnsafe();

                // Read back from disk & verify decryption matches plaintext
                var rawDisk = File.ReadAllText(_vaultPath, Encoding.UTF8);
                var verifiedEnv = JsonSerializer.Deserialize<VaultEnvelope>(rawDisk, JsonOpts);
                if (verifiedEnv == null || !verifiedEnv.Entries.TryGetValue(key, out var diskEntry))
                {
                    error = "Verification read-back failed: entry missing on disk.";
                    return false;
                }

                var decrypted = DecryptGcm(
                    _dek,
                    Convert.FromBase64String(diskEntry.NonceB64),
                    Convert.FromBase64String(diskEntry.TagB64),
                    Convert.FromBase64String(diskEntry.CipherB64));

                if (!decrypted.AsSpan().SequenceEqual(plainBytes))
                {
                    error = "Verification read-back mismatch.";
                    return false;
                }

                _generation++;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    public bool Delete(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        lock (_sync)
        {
            if (_vaultError != SecretErrorKind.None || _dek == null || _envelope == null)
                return false;

            if (!_envelope.Entries.Remove(key))
                return false;

            PersistEnvelopeAtomicUnsafe();
            _generation++;
            return true;
        }
    }

    public KeyPresence CheckKeys(IReadOnlyList<string> envKeys, bool keyRequired)
    {
        if (!keyRequired && envKeys.Count == 0)
            return KeyPresence.NotNeeded;

        if (envKeys.Count == 0)
            return KeyPresence.NotNeeded;

        int found = 0;
        bool unreadable = false;

        foreach (var k in envKeys)
        {
            var envVal = Environment.GetEnvironmentVariable(k);
            if (!string.IsNullOrWhiteSpace(envVal))
            {
                found++;
                continue;
            }

            var res = Read(k);
            if (res.Status == SecretReadStatus.Found && !string.IsNullOrWhiteSpace(res.Value))
            {
                found++;
            }
            else if (res.Status == SecretReadStatus.Error)
            {
                unreadable = true;
            }
        }

        if (unreadable && found < envKeys.Count)
            return KeyPresence.Unreadable;

        if (found == envKeys.Count)
            return KeyPresence.Ready;

        if (found > 0)
            return KeyPresence.Partial;

        return keyRequired ? KeyPresence.Missing : KeyPresence.NotNeeded;
    }

    /// <summary>
    /// Least-privilege secret resolution: resolves ONLY keys explicitly listed in allowlist.
    /// </summary>
    public IReadOnlyDictionary<string, string> ResolveAllowlisted(IEnumerable<string> allowlist)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in allowlist)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;

            var envVal = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(envVal))
            {
                result[key] = envVal;
                continue;
            }

            var read = Read(key);
            if (read.Status == SecretReadStatus.Found && !string.IsNullOrEmpty(read.Value))
            {
                result[key] = read.Value;
            }
        }
        return result;
    }

    private void PersistEnvelopeAtomicUnsafe()
    {
        var dir = Path.GetDirectoryName(_vaultPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = _vaultPath + $".tmp.{Guid.NewGuid():N}";
        var json = JsonSerializer.Serialize(_envelope, JsonOpts);
        if (!OperatingSystem.IsWindows() && !string.IsNullOrEmpty(dir))
        {
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        }
        File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        File.Move(tmp, _vaultPath, overwrite: true);
    }

    private static byte[] DeriveKek(string passphrase, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeyBytes);

    private static (byte[] Nonce, byte[] Tag, byte[] Cipher) EncryptGcm(byte[] key, byte[] plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var tag = new byte[TagBytes];
        var cipher = new byte[plaintext.Length];
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return (nonce, tag, cipher);
    }

    private static byte[] DecryptGcm(byte[] key, byte[] nonce, byte[] tag, byte[] cipher)
    {
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagBytes);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }
}
