#nullable enable

using System.Text;
using System.Text.RegularExpressions;

namespace FeenQR.Core.Terminal;

public sealed record ReportBlock(
    string Id,
    string SourcePanel,
    string Title,
    string? InputEcho,
    Dictionary<string, string> Metrics,
    List<string>? TableHeaders = null,
    List<List<string>>? TableRows = null,
    string? NarrativeMarkdown = null,
    DateTimeOffset? CapturedAtUtc = null);

/// <summary>
/// Cross-panel ReportInbox state modeled on Fincept's ReportInbox + ReportBuilderScreen.h:
/// - Single-step undoable AddBlock / RemoveBlock / MoveBlock
/// - Template variable substitution ({{analyst}}, {{horizon}}) + unresolved variable guard before export
/// - Clean Markdown report synthesis
/// </summary>
public sealed class ReportInboxState
{
    private static readonly Regex VarPlaceholderRegex = new(@"\{\{\s*([a-zA-Z0-9_.\-]+)\s*\}\}", RegexOptions.Compiled);

    private readonly Stack<List<ReportBlock>> _undoStack = new();
    private readonly Stack<List<ReportBlock>> _redoStack = new();

    public string Title { get; set; } = "FeenQR Quantitative Research Brief";
    public List<ReportBlock> Blocks { get; private set; } = new();
    public Dictionary<string, string> TemplateVariables { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["analyst"] = "FeenQR Quant Desk",
        ["horizon"] = "12M",
    };

    public event Action? OnChanged;

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public void AddBlock(ReportBlock block)
    {
        PushUndo();
        var stamped = block with
        {
            Id = string.IsNullOrWhiteSpace(block.Id) ? $"blk_{Guid.NewGuid():N}"[..10] : block.Id,
            CapturedAtUtc = block.CapturedAtUtc ?? DateTimeOffset.UtcNow,
        };
        Blocks.Add(stamped);
        OnChanged?.Invoke();
    }

    public bool RemoveBlock(string id)
    {
        int idx = Blocks.FindIndex(b => string.Equals(b.Id, id, StringComparison.Ordinal));
        if (idx < 0) return false;
        PushUndo();
        Blocks.RemoveAt(idx);
        OnChanged?.Invoke();
        return true;
    }

    public bool MoveBlock(string id, int delta)
    {
        int idx = Blocks.FindIndex(b => string.Equals(b.Id, id, StringComparison.Ordinal));
        if (idx < 0) return false;
        int next = Math.Clamp(idx + delta, 0, Blocks.Count - 1);
        if (next == idx) return false;

        PushUndo();
        var item = Blocks[idx];
        Blocks.RemoveAt(idx);
        Blocks.Insert(next, item);
        OnChanged?.Invoke();
        return true;
    }

    public bool Undo()
    {
        if (_undoStack.Count == 0) return false;
        _redoStack.Push(CloneBlocks(Blocks));
        Blocks = _undoStack.Pop();
        OnChanged?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0) return false;
        _undoStack.Push(CloneBlocks(Blocks));
        Blocks = _redoStack.Pop();
        OnChanged?.Invoke();
        return true;
    }

    public List<string> FindUnresolvedVariables()
    {
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Scan(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (Match m in VarPlaceholderRegex.Matches(text))
            {
                string key = m.Groups[1].Value;
                if (!TemplateVariables.TryGetValue(key, out var val) || string.IsNullOrWhiteSpace(val))
                {
                    missing.Add(key);
                }
            }
        }

        Scan(Title);
        foreach (var b in Blocks)
        {
            Scan(b.Title);
            Scan(b.InputEcho);
            Scan(b.NarrativeMarkdown);
            foreach (var kv in b.Metrics) Scan(kv.Value);
        }

        return missing.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public string ExportMarkdown()
    {
        string Substitute(string? s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return VarPlaceholderRegex.Replace(s, m =>
            {
                string key = m.Groups[1].Value;
                return TemplateVariables.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
                    ? val
                    : m.Value;
            });
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# {Substitute(Title)}");
        sb.AppendLine($"*Generated {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC*");
        sb.AppendLine();

        foreach (var b in Blocks)
        {
            sb.AppendLine($"## {Substitute(b.Title)}");
            sb.AppendLine($"*Source: {b.SourcePanel}*{(string.IsNullOrWhiteSpace(b.InputEcho) ? "" : $" | `{Substitute(b.InputEcho)}`")}");
            sb.AppendLine();

            if (b.Metrics.Count > 0)
            {
                sb.AppendLine("| Metric | Value |");
                sb.AppendLine("|---|---|");
                foreach (var kv in b.Metrics)
                {
                    sb.AppendLine($"| {kv.Key} | {Substitute(kv.Value)} |");
                }
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(b.NarrativeMarkdown))
            {
                sb.AppendLine(Substitute(b.NarrativeMarkdown));
                sb.AppendLine();
            }

            if (b.TableHeaders is { Count: > 0 } && b.TableRows is { Count: > 0 })
            {
                sb.AppendLine("| " + string.Join(" | ", b.TableHeaders) + " |");
                sb.AppendLine("|" + string.Join("|", b.TableHeaders.Select(_ => "---")) + "|");
                foreach (var row in b.TableRows.Take(20))
                {
                    sb.AppendLine("| " + string.Join(" | ", row) + " |");
                }
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private const int MaxUndoDepth = 50;

    private void PushUndo()
    {
        if (_undoStack.Count >= MaxUndoDepth)
        {
            var keep = _undoStack.Take(MaxUndoDepth - 1).Reverse().ToList();
            _undoStack.Clear();
            foreach (var item in keep) _undoStack.Push(item);
        }
        _undoStack.Push(CloneBlocks(Blocks));
        _redoStack.Clear();
    }

    private static List<ReportBlock> CloneBlocks(List<ReportBlock> src) =>
        src.Select(b => b with
        {
            Metrics = new Dictionary<string, string>(b.Metrics),
            TableHeaders = b.TableHeaders?.ToList(),
            TableRows = b.TableRows?.Select(r => r.ToList()).ToList(),
        }).ToList();
}
