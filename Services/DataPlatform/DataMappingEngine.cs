#nullable enable

using System.Globalization;
using System.Text.RegularExpressions;

namespace QuantResearchAgent.Services.DataPlatform;

public enum TargetSchemaKind
{
    Ohlcv,
    Quote,
    Order,
    Position,
    Portfolio,
    Instrument,
    TimeSeries,
    Macro,
    Custom
}

public enum DedupePolicy
{
    Keep,
    Drop,
    Flag
}

public sealed record FieldMappingRule(
    string SourceColumn,
    string TargetField,
    ColumnType TargetType,
    bool Required = false,
    string? DateFormat = null,
    double Scale = 1.0,
    string? DefaultValue = null,
    bool EuropeanNumberLocale = false);

public sealed record MappingSpec(
    string Name,
    TargetSchemaKind TargetSchema,
    List<FieldMappingRule> Fields,
    List<string>? NullTokens = null,
    List<string>? DedupeKeyFields = null,
    DedupePolicy Dedupe = DedupePolicy.Keep);

public sealed record CellIssue(
    int RowIndex,
    int ColIndex,
    string TargetField,
    string RawValue,
    string Reason);

public sealed record ParsedPeriod(
    string CanonicalCode,
    DateOnly StartDate,
    DateOnly EndDate);

public sealed record MappingResult(
    TabularTable Output,
    List<CellIssue> Issues,
    int TotalRows,
    int ValidRows,
    int DuplicateRows,
    Dictionary<long, CellIssue> CellIssueIndex);

/// <summary>
/// Pure cell-level schema mapping &amp; normalization engine modeled on Fincept's MappingSpec.h + MappingEngine.h:
/// - Synonym auto-suggestion for canonical financial columns
/// - Locale-aware numbers (1,234.50 vs 1.234,50, accounting negatives (5) -> -5, 12.5% -> 12.5, currency strips, scale)
/// - Fiscal/calendar period parsing (2024Q1, FY2024, 2024H1, 2024-05)
/// - Strict explicit DateFormat parsing (never guesses DMY vs MDY without an explicit format)
/// - Non-fatal per-cell issue indexing ((row &lt;&lt; 20) | col, capped at 20,000)
/// - Key-based deduplication (Keep | Drop | Flag)
/// </summary>
public sealed class DataMappingEngine
{
    public const int MaxCellIssues = 20_000;

    private static readonly HashSet<string> DefaultNullTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "null", "none", "na", "n/a", "#n/a", "#ref!", "#value!", "nan", "-", "—", "."
    };

    private static readonly Dictionary<string, string[]> FieldSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["date"] = ["date", "timestamp", "ts", "time", "datetime", "as_of", "asof", "trade_date", "period_end"],
        ["open"] = ["open", "o", "open_price", "px_open"],
        ["high"] = ["high", "h", "high_price", "px_high"],
        ["low"] = ["low", "l", "low_price", "px_low"],
        ["close"] = ["close", "c", "adj_close", "adj close", "price", "last", "px_last", "close_price"],
        ["volume"] = ["volume", "vol", "qty", "shares", "turnover"],
        ["symbol"] = ["symbol", "ticker", "sym", "instrument", "code", "asset", "security"],
        ["value"] = ["value", "val", "amount", "obs_value", "metric"],
        ["period"] = ["period", "quarter", "fiscal_period", "fq", "fy"],
        ["bid"] = ["bid", "bid_price", "px_bid"],
        ["ask"] = ["ask", "ask_price", "offer", "px_ask"],
        ["currency"] = ["currency", "ccy", "curr"],
        ["country"] = ["country", "iso", "iso3", "country_code", "region"],
        ["quantity"] = ["quantity", "qty", "units", "shares", "size", "position"],
        ["side"] = ["side", "direction", "action", "buy_sell"],
    };

    private static readonly Regex QuarterRegex = new(@"^(\d{4})[-/\s]?Q([1-4])$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FiscalYearRegex = new(@"^FY[-/\s]?(\d{4})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HalfYearRegex = new(@"^(\d{4})[-/\s]?H([12])$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex YearMonthRegex = new(@"^(\d{4})-(\d{2})$", RegexOptions.Compiled);
    private static readonly Regex YearOnlyRegex = new(@"^(\d{4})$", RegexOptions.Compiled);

    public static long MakeCellKey(int rowIndex, int colIndex) => ((long)rowIndex << 20) | (uint)colIndex;

    public string? SuggestSourceColumn(string targetField, IReadOnlyList<string> sourceHeaders)
    {
        if (string.IsNullOrWhiteSpace(targetField) || sourceHeaders.Count == 0) return null;

        // Exact match first
        foreach (var h in sourceHeaders)
        {
            if (string.Equals(h.Trim(), targetField.Trim(), StringComparison.OrdinalIgnoreCase))
                return h;
        }

        if (FieldSynonyms.TryGetValue(targetField.Trim(), out var synonyms))
        {
            foreach (var syn in synonyms)
            {
                var match = sourceHeaders.FirstOrDefault(h =>
                    string.Equals(NormalizeHeader(h), NormalizeHeader(syn), StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }
        }

        return null;
    }

    private static string NormalizeHeader(string header) =>
        header.Trim().Replace(' ', '_').Replace('-', '_').ToLowerInvariant();

    public bool TryParseNumber(string? raw, bool europeanLocale, double scale, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var s = raw.Trim();
        bool negative = false;
        if (s.StartsWith('(') && s.EndsWith(')') && s.Length >= 3)
        {
            negative = true;
            s = s[1..^1].Trim();
        }

        if (s.EndsWith('%'))
        {
            s = s[..^1].Trim();
        }

        // Strip common currency symbols
        foreach (var sym in new[] { "$", "€", "£", "¥", "CHF", "USD", "EUR", "GBP" })
        {
            if (s.StartsWith(sym, StringComparison.OrdinalIgnoreCase))
            {
                s = s[sym.Length..].Trim();
                break;
            }
        }

        if (s.StartsWith('+')) s = s[1..].Trim();
        else if (s.StartsWith('-'))
        {
            negative = !negative;
            s = s[1..].Trim();
        }

        if (string.IsNullOrEmpty(s)) return false;

        if (europeanLocale)
        {
            s = s.Replace(".", string.Empty, StringComparison.Ordinal)
                 .Replace(',', '.');
        }
        else
        {
            s = s.Replace(",", string.Empty, StringComparison.Ordinal);
        }

        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return false;

        if (!double.IsFinite(parsed)) return false;

        value = (negative ? -parsed : parsed) * scale;
        return double.IsFinite(value);
    }

    public bool TryParsePeriod(string? raw, out ParsedPeriod period)
    {
        period = default!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();

        var qm = QuarterRegex.Match(s);
        if (qm.Success)
        {
            int y = int.Parse(qm.Groups[1].Value, CultureInfo.InvariantCulture);
            int q = int.Parse(qm.Groups[2].Value, CultureInfo.InvariantCulture);
            int startMonth = (q - 1) * 3 + 1;
            int endMonth = startMonth + 2;
            period = new ParsedPeriod(
                $"{y}-Q{q}",
                new DateOnly(y, startMonth, 1),
                new DateOnly(y, endMonth, DateTime.DaysInMonth(y, endMonth)));
            return true;
        }

        var fy = FiscalYearRegex.Match(s);
        if (fy.Success)
        {
            int y = int.Parse(fy.Groups[1].Value, CultureInfo.InvariantCulture);
            period = new ParsedPeriod($"FY{y}", new DateOnly(y, 1, 1), new DateOnly(y, 12, 31));
            return true;
        }

        var hm = HalfYearRegex.Match(s);
        if (hm.Success)
        {
            int y = int.Parse(hm.Groups[1].Value, CultureInfo.InvariantCulture);
            int h = int.Parse(hm.Groups[2].Value, CultureInfo.InvariantCulture);
            var start = h == 1 ? new DateOnly(y, 1, 1) : new DateOnly(y, 7, 1);
            var end = h == 1 ? new DateOnly(y, 6, 30) : new DateOnly(y, 12, 31);
            period = new ParsedPeriod($"{y}-H{h}", start, end);
            return true;
        }

        var ym = YearMonthRegex.Match(s);
        if (ym.Success)
        {
            int y = int.Parse(ym.Groups[1].Value, CultureInfo.InvariantCulture);
            int m = int.Parse(ym.Groups[2].Value, CultureInfo.InvariantCulture);
            if (m is >= 1 and <= 12)
            {
                period = new ParsedPeriod(
                    $"{y:D4}-{m:D2}",
                    new DateOnly(y, m, 1),
                    new DateOnly(y, m, DateTime.DaysInMonth(y, m)));
                return true;
            }
        }

        var yr = YearOnlyRegex.Match(s);
        if (yr.Success)
        {
            int y = int.Parse(yr.Groups[1].Value, CultureInfo.InvariantCulture);
            if (y is >= 1900 and <= 2200)
            {
                period = new ParsedPeriod($"{y}", new DateOnly(y, 1, 1), new DateOnly(y, 12, 31));
                return true;
            }
        }

        return false;
    }

    public MappingResult Transform(TabularTable source, MappingSpec spec)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(spec);

        var nullSet = new HashSet<string>(DefaultNullTokens, StringComparer.OrdinalIgnoreCase);
        if (spec.NullTokens != null)
        {
            foreach (var tok in spec.NullTokens) nullSet.Add(tok);
        }

        var srcColIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < source.Columns.Count; i++)
        {
            srcColIndex[source.Columns[i].Name] = i;
        }

        var outCols = spec.Fields.Select(f => new TabularColumn(f.TargetField, f.TargetType)).ToList();
        if (spec.Dedupe == DedupePolicy.Flag)
        {
            outCols.Add(new TabularColumn("_is_duplicate", ColumnType.Bool));
        }

        var outRows = new List<List<object?>>(source.Rows.Count);
        var issues = new List<CellIssue>();
        var issueIndex = new Dictionary<long, CellIssue>();
        var seenDedupeKeys = new HashSet<string>(StringComparer.Ordinal);
        int validRows = 0;
        int duplicateRows = 0;

        var dedupeIndices = new List<int>();
        if (spec.DedupeKeyFields != null)
        {
            foreach (var keyField in spec.DedupeKeyFields)
            {
                int idx = spec.Fields.FindIndex(f => string.Equals(f.TargetField, keyField, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) dedupeIndices.Add(idx);
            }
        }

        for (int r = 0; r < source.Rows.Count; r++)
        {
            var srcRow = source.Rows[r];
            var mappedRow = new List<object?>(outCols.Count);
            bool rowHasIssue = false;

            for (int c = 0; c < spec.Fields.Count; c++)
            {
                var rule = spec.Fields[c];
                string? rawStr = null;
                if (srcColIndex.TryGetValue(rule.SourceColumn, out int sIdx) && sIdx < srcRow.Count && srcRow[sIdx] != null)
                {
                    rawStr = Convert.ToString(srcRow[sIdx], CultureInfo.InvariantCulture);
                }

                bool isNull = rawStr == null || nullSet.Contains(rawStr.Trim());
                if (isNull)
                {
                    if (!string.IsNullOrEmpty(rule.DefaultValue))
                    {
                        rawStr = rule.DefaultValue;
                        isNull = false;
                    }
                    else
                    {
                        if (rule.Required)
                        {
                            rowHasIssue = true;
                            AddIssue(issues, issueIndex, outRows.Count, c, rule.TargetField, rawStr ?? string.Empty, "Required value is missing");
                        }
                        mappedRow.Add(null);
                        continue;
                    }
                }

                if (TryConvertCell(rawStr!, rule, out object? converted, out string? failReason))
                {
                    mappedRow.Add(converted);
                }
                else
                {
                    rowHasIssue = true;
                    AddIssue(issues, issueIndex, outRows.Count, c, rule.TargetField, rawStr!, failReason ?? "Conversion failed");
                    mappedRow.Add(null);
                }
            }

            bool isDup = false;
            if (dedupeIndices.Count > 0)
            {
                var key = string.Join('\u001f', dedupeIndices.Select(i => Convert.ToString(mappedRow[i], CultureInfo.InvariantCulture) ?? ""));
                if (!seenDedupeKeys.Add(key))
                {
                    isDup = true;
                    duplicateRows++;
                }
            }

            if (isDup && spec.Dedupe == DedupePolicy.Drop)
            {
                continue;
            }

            if (spec.Dedupe == DedupePolicy.Flag)
            {
                mappedRow.Add(isDup);
            }

            if (!rowHasIssue) validRows++;
            outRows.Add(mappedRow);
        }

        var outputTable = new TabularTable(
            spec.Name,
            outCols,
            outRows,
            source.AsOf ?? DateTimeOffset.UtcNow,
            source.Truncated,
            source.NextCursor);

        return new MappingResult(outputTable, issues, source.Rows.Count, validRows, duplicateRows, issueIndex);
    }

    private static void AddIssue(
        List<CellIssue> issues,
        Dictionary<long, CellIssue> issueIndex,
        int rowIndex,
        int colIndex,
        string targetField,
        string rawValue,
        string reason)
    {
        if (issues.Count >= MaxCellIssues) return;
        var issue = new CellIssue(rowIndex, colIndex, targetField, rawValue, reason);
        issues.Add(issue);
        issueIndex[MakeCellKey(rowIndex, colIndex)] = issue;
    }

    private bool TryConvertCell(string raw, FieldMappingRule rule, out object? converted, out string? error)
    {
        converted = null;
        error = null;
        var s = raw.Trim();

        switch (rule.TargetType)
        {
            case ColumnType.String:
            case ColumnType.Json:
                converted = s;
                return true;

            case ColumnType.Number:
                if (TryParseNumber(s, rule.EuropeanNumberLocale, rule.Scale, out double d))
                {
                    converted = d;
                    return true;
                }
                error = $"Invalid number '{s}'";
                return false;

            case ColumnType.Integer:
                if (TryParseNumber(s, rule.EuropeanNumberLocale, rule.Scale, out double numForInt) &&
                    Math.Abs(numForInt) <= long.MaxValue)
                {
                    converted = (long)Math.Round(numForInt);
                    return true;
                }
                error = $"Invalid integer '{s}'";
                return false;

            case ColumnType.Bool:
                switch (s.ToLowerInvariant())
                {
                    case "true" or "1" or "yes" or "y":
                        converted = true;
                        return true;
                    case "false" or "0" or "no" or "n":
                        converted = false;
                        return true;
                    default:
                        error = $"Invalid boolean '{s}'";
                        return false;
                }

            case ColumnType.Date:
                if (!string.IsNullOrWhiteSpace(rule.DateFormat))
                {
                    if (DateOnly.TryParseExact(s, rule.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dExact))
                    {
                        converted = dExact.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        return true;
                    }
                    error = $"Date '{s}' does not match '{rule.DateFormat}'";
                    return false;
                }
                if (DateOnly.TryParseExact(s, ["yyyy-MM-dd", "yyyy/MM/dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dIso))
                {
                    converted = dIso.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    return true;
                }
                error = $"Ambiguous or invalid date '{s}'; specify explicit DateFormat";
                return false;

            case ColumnType.DateTime:
                if (!string.IsNullOrWhiteSpace(rule.DateFormat))
                {
                    if (DateTimeOffset.TryParseExact(s, rule.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dtExact))
                    {
                        converted = dtExact.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                        return true;
                    }
                    error = $"DateTime '{s}' does not match '{rule.DateFormat}'";
                    return false;
                }
                if (DateTimeOffset.TryParseExact(
                        s,
                        ["yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.fffZ", "yyyy-MM-dd HH:mm:ss", "O"],
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal,
                        out var dtIso))
                {
                    converted = dtIso.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                    return true;
                }
                error = $"Ambiguous or invalid datetime '{s}'; specify explicit DateFormat";
                return false;

            case ColumnType.Period:
                if (TryParsePeriod(s, out var period))
                {
                    converted = period.CanonicalCode;
                    return true;
                }
                error = $"Invalid period '{s}'";
                return false;

            default:
                converted = s;
                return true;
        }
    }
}
