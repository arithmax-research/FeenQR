using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuantResearchAgent.Services.Python;

namespace Server.Services;

public sealed class NotebookRunRequest
{
    public string Code { get; set; } = string.Empty;
    public List<string>? Symbols { get; set; }
    public string? SymbolsCsv { get; set; }
    public string Range { get; set; } = "2y";
    public int TimeoutSeconds { get; set; } = 15;
}

public sealed class NotebookKpiOutput
{
    public string Label { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Tone { get; set; } = "neutral";
}

public sealed class NotebookTableOutput
{
    public string? Title { get; set; }
    public List<string> Headers { get; set; } = new();
    public List<List<string>> Rows { get; set; } = new();
}

public sealed class NotebookChartSeries
{
    public string Label { get; set; } = string.Empty;
    public List<double> Values { get; set; } = new();
}

public sealed class NotebookChartOutput
{
    public string? Title { get; set; }
    public List<string> Dates { get; set; } = new();
    public string Prefix { get; set; } = string.Empty;
    public string Suffix { get; set; } = string.Empty;
    public List<NotebookChartSeries> Series { get; set; } = new();
}

public sealed class NotebookBarItem
{
    public string Label { get; set; } = string.Empty;
    public double Value { get; set; }
}

public sealed class NotebookBarChartOutput
{
    public string? Title { get; set; }
    public List<NotebookBarItem> Items { get; set; } = new();
}

public sealed class NotebookRunResult
{
    public bool Success { get; set; }
    public long ElapsedMs { get; set; }
    public List<string> LoadedSymbols { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string Stdout { get; set; } = string.Empty;
    public string Stderr { get; set; } = string.Empty;
    public List<NotebookKpiOutput> Kpis { get; set; } = new();
    public List<NotebookTableOutput> Tables { get; set; } = new();
    public List<NotebookChartOutput> Charts { get; set; } = new();
    public List<NotebookBarChartOutput> Bars { get; set; } = new();
}

/// <summary>
/// Sandboxed BQuant Python Notebook execution engine.
/// Pre-loads live market bars from FeenQR into an isolated temp context, validates the user
/// script AST against an explicit quant-safe whitelist, and executes under python3 -I -B with
/// strict timeout and output caps.
/// </summary>
public sealed class QuantNotebookEngine
{
    private const int MaxSymbols = 20;
    private const int MaxOutputChars = 131_072; // 128 KB

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly QuantBacktestEngine _backtestEngine;
    private readonly PythonExecutionPool _pythonPool;
    private readonly ILogger<QuantNotebookEngine> _logger;

    public QuantNotebookEngine(
        QuantBacktestEngine backtestEngine,
        ILogger<QuantNotebookEngine> logger,
        PythonExecutionPool? pythonPool = null)
    {
        _backtestEngine = backtestEngine;
        _logger = logger;
        _pythonPool = pythonPool ?? new PythonExecutionPool();
    }

    public async Task<NotebookRunResult> RunAsync(NotebookRunRequest req, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new NotebookRunResult();

        if (string.IsNullOrWhiteSpace(req.Code))
        {
            result.Stderr = "Notebook code cannot be empty.";
            return result;
        }

        if (req.Code.Length > 65_536)
        {
            result.Stderr = "Notebook script exceeds maximum size (64 KB).";
            return result;
        }

        var symbols = ParseSymbols(req.Symbols, req.SymbolsCsv);
        var range = NormalizeRange(req.Range);
        int timeoutSec = Math.Clamp(req.TimeoutSeconds <= 0 ? 15 : req.TimeoutSeconds, 2, 20);

        // Pre-fetch real OHLCV market data in C# so the sandboxed Python script needs zero network access.
        var marketData = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
        var fetchTasks = symbols.Select(async sym =>
        {
            try
            {
                var bars = await _backtestEngine.FetchDailyBarsAsync(sym, range, ct);
                return (Symbol: sym, Bars: bars, Error: (string?)null);
            }
            catch (Exception ex)
            {
                return (Symbol: sym, Bars: new List<OhlcvBar>(), Error: ex.Message);
            }
        });

        var fetched = await Task.WhenAll(fetchTasks);
        foreach (var item in fetched)
        {
            if (item.Bars.Count > 0)
            {
                result.LoadedSymbols.Add(item.Symbol);
                marketData[item.Symbol] = item.Bars.Select(b => (object)new
                {
                    date = b.Date.ToString("yyyy-MM-dd"),
                    open = Math.Round(b.Open, 4),
                    high = Math.Round(b.High, 4),
                    low = Math.Round(b.Low, 4),
                    close = Math.Round(b.Close, 4),
                    volume = b.Volume,
                }).ToList();
            }
            else
            {
                result.Warnings.Add($"Could not load {item.Symbol}: {item.Error ?? "no bars returned"}");
            }
        }

        var workDir = Path.Combine(Path.GetTempPath(), $"feenqr-nb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            var dataPath = Path.Combine(workDir, "market_data.json");
            var userCodePath = Path.Combine(workDir, "user_script.py");
            var outputPath = Path.Combine(workDir, "output.json");
            var harnessPath = Path.Combine(workDir, "harness.py");

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await File.WriteAllTextAsync(dataPath, JsonSerializer.Serialize(marketData, JsonOpts), utf8NoBom, ct);
            await File.WriteAllTextAsync(userCodePath, req.Code, utf8NoBom, ct);
            await File.WriteAllTextAsync(harnessPath, BuildPythonHarness(), utf8NoBom, ct);

            var runResult = await _pythonPool.RunAsync(
                new[] { harnessPath, dataPath, userCodePath, outputPath },
                new PythonRunOptions
                {
                    WorkingDirectory = workDir,
                    Timeout = TimeSpan.FromSeconds(timeoutSec),
                    MaxOutputBytes = MaxOutputChars,
                    IsolatedMode = true,
                    CredentialAllowlist = Array.Empty<string>(),
                },
                ct);

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            result.Stdout = Truncate(runResult.Stdout, MaxOutputChars);

            if (runResult.TimedOut)
            {
                result.Success = false;
                result.Stderr = $"Execution timed out after {timeoutSec}s. Reduce loop iterations or simplify the script.";
                return result;
            }

            if (File.Exists(outputPath))
            {
                var rawOut = await File.ReadAllTextAsync(outputPath, Encoding.UTF8, ct);
                var parsed = JsonSerializer.Deserialize<HarnessPayload>(rawOut, JsonOpts);
                if (parsed != null)
                {
                    result.Success = parsed.Success && runResult.ExitCode == 0;
                    result.Kpis = parsed.Kpis ?? new();
                    result.Tables = parsed.Tables ?? new();
                    result.Charts = parsed.Charts ?? new();
                    result.Bars = parsed.Bars ?? new();
                    if (!string.IsNullOrWhiteSpace(parsed.Error))
                    {
                        result.Stderr = parsed.Error;
                    }
                }
            }

            var procErr = Truncate(runResult.Stderr, MaxOutputChars);
            if (!string.IsNullOrWhiteSpace(procErr))
            {
                result.Stderr = string.IsNullOrWhiteSpace(result.Stderr)
                    ? procErr
                    : $"{result.Stderr}\n{procErr}";
            }

            if (runResult.ExitCode != 0)
            {
                result.Success = false;
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            result.Success = false;
            result.Stderr = $"Notebook runner error: {ex.Message}";
            _logger.LogWarning(ex, "QuantNotebookEngine execution failed");
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                    Directory.Delete(workDir, recursive: true);
            }
            catch { }
        }

        return result;
    }

    private static List<string> ParseSymbols(List<string>? symbols, string? symbolsCsv)
    {
        var list = new List<string>();
        if (symbols != null) list.AddRange(symbols);
        if (!string.IsNullOrWhiteSpace(symbolsCsv))
        {
            list.AddRange(symbolsCsv.Split(new[] { ',', ';', ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries));
        }

        var cleaned = list
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => s.Length is >= 1 and <= 16)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxSymbols)
            .ToList();

        if (cleaned.Count == 0)
        {
            cleaned.AddRange(new[] { "NVDA", "SPY", "QQQ", "TLT", "GLD" });
        }

        return cleaned;
    }

    private static string NormalizeRange(string? range) => (range ?? "2y").Trim().ToLowerInvariant() switch
    {
        "6mo" or "6m" => "6mo",
        "1y" => "1y",
        "2y" => "2y",
        "5y" => "5y",
        _ => "2y",
    };

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "\n... [output truncated]";

    private sealed class HarnessPayload
    {
        public bool Success { get; set; }
        public string? Error { get; set; }
        public List<NotebookKpiOutput>? Kpis { get; set; }
        public List<NotebookTableOutput>? Tables { get; set; }
        public List<NotebookChartOutput>? Charts { get; set; }
        public List<NotebookBarChartOutput>? Bars { get; set; }
    }

    /// <summary>
    /// Isolated Python AST validator + FeenQR quant helper runtime.
    /// Runs BEFORE user code using full stdlib to load JSON, then switches to a strict
    /// AST check + restricted builtins namespace for user script execution.
    /// </summary>
    private static string BuildPythonHarness() =>
"""
import ast
import json
import math
import statistics
import sys
import traceback
import datetime
import collections
import itertools
import functools
import re

try:
    import numpy as np
except Exception:
    np = None

ALLOWED_MODULES = {
    "math", "statistics", "numpy", "pandas", "scipy", "scipy.stats", "scipy.optimize", "scipy.linalg",
    "datetime", "collections", "itertools", "functools", "json", "re",
    "decimal", "fractions", "random", "bisect", "heapq"
}


def _module_allowed(name):
    # Exact module names only: submodules such as numpy.ctypeslib / numpy.f2py / pandas.io are NOT allowed.
    return name in ALLOWED_MODULES or name in ("numpy.random", "numpy.linalg", "pandas.core")


def _apply_limits():
    try:
        import resource
        resource.setrlimit(resource.RLIMIT_AS, (768 * 1024 * 1024, 768 * 1024 * 1024))
        resource.setrlimit(resource.RLIMIT_CPU, (20, 20))
        resource.setrlimit(resource.RLIMIT_FSIZE, (16 * 1024 * 1024, 16 * 1024 * 1024))
    except Exception:
        pass


def _strip_io(mod, names):
    for n in names:
        if mod is not None and hasattr(mod, n):
            try:
                setattr(mod, n, None)
            except Exception:
                pass


NUMPY_IO = ["fromfile", "loadtxt", "genfromtxt", "save", "savez", "savez_compressed", "load", "memmap", "savetxt", "tofile", "fromregex"]
PANDAS_IO = ["read_csv", "read_table", "read_fwf", "read_json", "read_html", "read_xml", "read_clipboard", "read_excel",
             "read_hdf", "read_feather", "read_parquet", "read_orc", "read_sas", "read_spss", "read_sql", "read_sql_query",
             "read_sql_table", "read_gbq", "read_stata", "read_pickle"]
PANDAS_FRAME_IO = ["to_csv", "to_pickle", "to_parquet", "to_hdf", "to_sql", "to_json", "to_excel", "to_feather", "to_stata", "to_clipboard", "to_xml", "to_html", "to_orc", "to_gbq"]

BANNED_CALLS = {
    "open", "eval", "exec", "compile", "__import__", "input", "breakpoint",
    "globals", "locals", "vars", "getattr", "setattr", "delattr", "dir",
    "memoryview", "type"
}

BANNED_ATTRS = {
    "__subclasses__", "__bases__", "__mro__", "__globals__", "__builtins__",
    "__class__", "__dict__", "__code__", "__closure__", "__import__",
    "__loader__", "__spec__", "__file__", "__cached__", "__init_subclass__",
    "system", "popen", "execv", "execl", "spawnv", "fork", "kill", "remove", "unlink", "rmdir"
}


def validate_ast(source: str) -> None:
    tree = ast.parse(source, filename="notebook.py", mode="exec")
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for alias in node.names:
                root = alias.name.split(".")[0]
                if not _module_allowed(alias.name):
                    raise PermissionError(f"Import '{alias.name}' is not allowed in the BQuant sandbox.")
        elif isinstance(node, ast.ImportFrom):
            mod = node.module or ""
            root = mod.split(".")[0]
            if not _module_allowed(mod):
                raise PermissionError(f"Import from '{mod}' is not allowed in the BQuant sandbox.")
        elif isinstance(node, ast.Attribute):
            if node.attr in BANNED_ATTRS or node.attr.startswith("_") or node.attr in ("format", "format_map", "ctypeslib", "f2py"):
                raise PermissionError(f"Access to attribute '{node.attr}' is blocked in the BQuant sandbox.")
        elif isinstance(node, ast.Call):
            if isinstance(node.func, ast.Name) and node.func.id in BANNED_CALLS:
                raise PermissionError(f"Builtin '{node.func.id}()' is blocked in the BQuant sandbox.")


def _safe_import(name, globals=None, locals=None, fromlist=(), level=0):
    if not _module_allowed(name):
        raise PermissionError(f"Import '{name}' is not allowed in the BQuant sandbox.")
    return __import__(name, globals, locals, fromlist, level)


def _to_float_list(seq):
    if hasattr(seq, "tolist"):
        seq = seq.tolist()
    out = []
    for x in seq:
        try:
            v = float(x)
            if math.isfinite(v):
                out.append(round(v, 6))
        except Exception:
            pass
    return out


class FeenQuantApi:
    def __init__(self, market_data):
        self._data = {k.upper(): v for k, v in market_data.items()}
        self._kpis = []
        self._tables = []
        self._charts = []
        self._bars = []

    def symbols(self):
        return list(self._data.keys())

    def bars(self, symbol):
        s = str(symbol).upper()
        if s not in self._data:
            raise KeyError(f"Symbol '{s}' was not loaded. Add it to the Symbols bar above.")
        return list(self._data[s])

    def dates(self, symbol):
        return [b["date"] for b in self.bars(symbol)]

    def prices(self, symbol):
        vals = [float(b["close"]) for b in self.bars(symbol)]
        return np.array(vals, dtype=float) if np is not None else vals

    def returns(self, symbol, log=False):
        p = self.prices(symbol)
        if np is not None:
            if len(p) < 2:
                return np.array([], dtype=float)
            return np.diff(np.log(p)) if log else (np.diff(p) / p[:-1])
        if len(p) < 2:
            return []
        return [math.log(p[i] / p[i - 1]) if log else (p[i] / p[i - 1] - 1.0) for i in range(1, len(p))]

    def aligned_prices(self, symbols=None):
        syms = [str(s).upper() for s in (symbols or self.symbols())]
        syms = [s for s in syms if s in self._data]
        if not syms:
            raise ValueError("No loaded market symbols available. Check the Symbols input bar.")
        maps = {s: {b["date"]: float(b["close"]) for b in self._data[s]} for s in syms}
        common = sorted(set.intersection(*(set(m.keys()) for m in maps.values())))
        if not common:
            raise ValueError("No overlapping trading dates across selected symbols.")
        out = {}
        for s in syms:
            vals = [maps[s][d] for d in common]
            out[s] = np.array(vals, dtype=float) if np is not None else vals
        return common, out

    def sharpe(self, returns, rf_annual=0.043):
        arr = _to_float_list(returns)
        if len(arr) < 2:
            return 0.0
        rf_daily = rf_annual / 252.0
        ex = [r - rf_daily for r in arr]
        mean = sum(ex) / len(ex)
        var = sum((x - mean) ** 2 for x in ex) / max(1, len(ex) - 1)
        sd = math.sqrt(var)
        return (mean / sd) * math.sqrt(252.0) if sd > 1e-12 else 0.0

    def max_drawdown(self, prices_or_equity):
        arr = _to_float_list(prices_or_equity)
        if not arr:
            return 0.0
        peak = arr[0]
        mdd = 0.0
        for v in arr:
            if v > peak:
                peak = v
            if peak > 0:
                dd = (v / peak) - 1.0
                if dd < mdd:
                    mdd = dd
        return mdd

    def kpi(self, label, value, tone="neutral"):
        if len(self._kpis) >= 16:
            return
        t = str(tone).lower()
        if t not in ("neutral", "positive", "negative", "accent"):
            t = "neutral"
        self._kpis.append({"label": str(label), "value": str(value), "tone": t})

    def table(self, headers, rows, title=None):
        if len(self._tables) >= 8:
            return
        clean_headers = [str(h) for h in headers][:16]
        clean_rows = [[str(cell) for cell in row][:len(clean_headers)] for row in list(rows)[:200]]
        self._tables.append({"title": str(title) if title else None, "headers": clean_headers, "rows": clean_rows})

    def chart(self, series_or_label, values=None, dates=None, title=None, prefix="", suffix=""):
        if len(self._charts) >= 6:
            return
        series_list = []
        if isinstance(series_or_label, dict):
            for k, v in list(series_or_label.items())[:8]:
                vals = _to_float_list(v)
                if len(vals) >= 2:
                    series_list.append({"label": str(k), "values": vals})
        else:
            vals = _to_float_list(values or [])
            if len(vals) >= 2:
                series_list.append({"label": str(series_or_label), "values": vals})
        if not series_list:
            return
        # Downsample very long series to keep SVG crisp
        max_pts = 260
        date_list = [str(d) for d in dates] if dates is not None else []
        for s in series_list:
            if len(s["values"]) > max_pts:
                step = (len(s["values"]) - 1) / (max_pts - 1)
                s["values"] = [s["values"][min(int(round(i * step)), len(s["values"]) - 1)] for i in range(max_pts)]
        if len(date_list) > max_pts:
            step = (len(date_list) - 1) / (max_pts - 1)
            date_list = [date_list[min(int(round(i * step)), len(date_list) - 1)] for i in range(max_pts)]
        self._charts.append({
            "title": str(title) if title else None,
            "dates": date_list,
            "prefix": str(prefix or ""),
            "suffix": str(suffix or ""),
            "series": series_list,
        })

    def bar(self, items, title=None):
        if len(self._bars) >= 6:
            return
        pairs = list(items.items()) if isinstance(items, dict) else list(items)
        clean = []
        for k, v in pairs[:40]:
            try:
                fv = float(v)
                if math.isfinite(fv):
                    clean.append({"label": str(k), "value": round(fv, 4)})
            except Exception:
                pass
        if clean:
            self._bars.append({"title": str(title) if title else None, "items": clean})


def main():
    data_path, script_path, out_path = sys.argv[1], sys.argv[2], sys.argv[3]
    with open(data_path, "r", encoding="utf-8-sig") as f:
        market_data = json.load(f)
    with open(script_path, "r", encoding="utf-8-sig") as f:
        source = f.read()

    feen = FeenQuantApi(market_data)
    payload = {"success": False, "error": None, "kpis": [], "tables": [], "charts": [], "bars": []}

    safe_builtins = {
        "abs": abs, "all": all, "any": any, "bool": bool, "complex": complex,
        "dict": dict, "divmod": divmod, "enumerate": enumerate, "filter": filter,
        "float": float, "frozenset": frozenset, "int": int,
        "isinstance": isinstance, "iter": iter, "len": len, "list": list,
        "map": map, "max": max, "min": min, "next": next, "pow": pow,
        "print": print, "range": range, "repr": repr, "reversed": reversed,
        "round": round, "set": set, "slice": slice, "sorted": sorted,
        "str": str, "sum": sum, "tuple": tuple, "zip": zip,
        "Exception": Exception, "ValueError": ValueError, "TypeError": TypeError,
        "KeyError": KeyError, "IndexError": IndexError, "ZeroDivisionError": ZeroDivisionError,
        "RuntimeError": RuntimeError, "StopIteration": StopIteration,
        "__import__": _safe_import,
    }

    env = {
        "__builtins__": safe_builtins,
        "feen": feen,
        "math": math,
        "statistics": statistics,
        "datetime": datetime,
        "collections": collections,
        "itertools": itertools,
        "functools": functools,
        "json": json,
        "re": re,
    }
    if np is not None:
        env["np"] = np
        env["numpy"] = np

    _apply_limits()
    _strip_io(np, NUMPY_IO)
    try:
        import pandas as _pd
        _strip_io(_pd, PANDAS_IO)
        _strip_io(_pd.DataFrame, PANDAS_FRAME_IO)
        _strip_io(_pd.Series, PANDAS_FRAME_IO)
    except Exception:
        pass

    try:
        validate_ast(source)
        compiled = compile(source, "notebook.py", "exec")
        exec(compiled, env, env)
        payload["success"] = True
    except Exception as exc:
        tb = traceback.format_exc()
        payload["success"] = False
        payload["error"] = f"{type(exc).__name__}: {exc}\n{tb}"

    payload["kpis"] = feen._kpis
    payload["tables"] = feen._tables
    payload["charts"] = feen._charts
    payload["bars"] = feen._bars

    with open(out_path, "w", encoding="utf-8") as f:
        json.dump(payload, f)

    sys.exit(0 if payload["success"] else 1)


if __name__ == "__main__":
    main()
""";
}
