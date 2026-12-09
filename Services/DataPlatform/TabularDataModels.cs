#nullable enable

using System.Text.RegularExpressions;

namespace QuantResearchAgent.Services.DataPlatform;

public enum ColumnType
{
    String,
    Integer,
    Number,
    Bool,
    Date,
    DateTime,
    Period,
    Json
}

public sealed record TabularColumn(string Name, ColumnType Type);

public sealed record TabularTable(
    string Name,
    List<TabularColumn> Columns,
    List<List<object?>> Rows,
    DateTimeOffset? AsOf = null,
    bool Truncated = false,
    string? NextCursor = null);

public enum SourceErrorKind
{
    MissingKey,
    AuthFailed,
    RateLimited,
    UpstreamDown,
    BadArgs,
    NoData,
    NotSupported,
    Unknown
}

public sealed record SourceError(
    SourceErrorKind Kind,
    string Message,
    int? RetryAfterSeconds = null,
    List<string>? EnvKeys = null,
    string? DocsUrl = null)
{
    private static readonly Regex QuerySecretRegex = new(
        @"([?&](?:api_?key|apikey|token|access_token|secret|password|pass|auth|key)=)([^&\s""']+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BearerSecretRegex = new(
        @"(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeaderSecretRegex = new(
        @"((?:x-api-key|authorization|x-alpaca-api-key|x-alpaca-secret-key)\s*[:=]\s*)([^\s,;""']+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string ScrubSecrets(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var scrubbed = QuerySecretRegex.Replace(raw, "$1[REDACTED]");
        scrubbed = BearerSecretRegex.Replace(scrubbed, "$1[REDACTED]");
        scrubbed = HeaderSecretRegex.Replace(scrubbed, "$1[REDACTED]");
        return scrubbed;
    }

    public static SourceError CreateScrubbed(
        SourceErrorKind kind,
        string rawMessage,
        int? retryAfterSeconds = null,
        List<string>? envKeys = null,
        string? docsUrl = null) =>
        new(kind, ScrubSecrets(rawMessage), retryAfterSeconds, envKeys, docsUrl);
}

public sealed record TabularResult(
    bool Success,
    List<TabularTable> Tables,
    SourceError? Error = null,
    long ElapsedMs = 0,
    bool FromCache = false,
    string? SourceId = null)
{
    public static TabularResult Fail(SourceError error, long elapsedMs = 0, string? sourceId = null) =>
        new(false, new List<TabularTable>(), error, elapsedMs, false, sourceId);

    public static TabularResult Ok(List<TabularTable> tables, long elapsedMs = 0, bool fromCache = false, string? sourceId = null) =>
        new(true, tables, null, elapsedMs, fromCache, sourceId);
}
