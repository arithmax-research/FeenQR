#nullable enable

using System.Text.RegularExpressions;

namespace FeenQR.Core.Terminal;

public sealed record ActionParameterSlot(
    string Name,
    string Type = "string",
    bool Required = false,
    string? DefaultValue = null,
    string? SuggestionSource = null);

public sealed record ActionContext(
    bool IsFrameLocked = false,
    int MonitorCount = 1,
    SymbolGroup ActiveGroup = SymbolGroup.A,
    string? ActiveScreenId = null);

public sealed record ActionDef(
    string Id,
    string Display,
    string Category,
    List<string> Aliases,
    string? DefaultHotkey,
    List<ActionParameterSlot> Parameters,
    Func<ActionContext, bool>? Predicate = null);

public sealed record ActionSearchItem(ActionDef Action, bool IsEnabled);

public sealed class ActionRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ActionDef> _actions = new(StringComparer.OrdinalIgnoreCase);

    public ActionRegistry()
    {
        RegisterBuiltIns();
    }

    public void Register(ActionDef def)
    {
        ArgumentNullException.ThrowIfNull(def);
        lock (_sync)
        {
            _actions[def.Id] = def;
        }
    }

    public bool TryGet(string idOrAlias, out ActionDef def)
    {
        if (!string.IsNullOrWhiteSpace(idOrAlias))
        {
            var clean = idOrAlias.Trim();
            lock (_sync)
            {
                if (_actions.TryGetValue(clean, out def!)) return true;
                foreach (var a in _actions.Values)
                {
                    if (a.Aliases.Any(al => string.Equals(al, clean, StringComparison.OrdinalIgnoreCase)))
                    {
                        def = a;
                        return true;
                    }
                }
            }
        }
        def = default!;
        return false;
    }

    public IReadOnlyList<ActionSearchItem> Search(string? query, ActionContext ctx)
    {
        List<ActionDef> snapshot;
        lock (_sync)
        {
            snapshot = _actions.Values.OrderBy(a => a.Category).ThenBy(a => a.Display).ToList();
        }

        string q = (query ?? string.Empty).Trim();
        return snapshot
            .Where(a => string.IsNullOrEmpty(q) ||
                        a.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        a.Display.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        a.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        a.Aliases.Any(al => al.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .Select(a => new ActionSearchItem(a, a.Predicate == null || a.Predicate(ctx)))
            .ToList();
    }

    private void RegisterBuiltIns()
    {
        Register(new ActionDef("nav.backtest", "Open Backtesting Workbench", "Navigation", ["BT", "BACKTEST"], null,
            [new("symbol", "symbol", false, null, "symbol")]));
        Register(new ActionDef("nav.report", "Open Report Builder", "Navigation", ["RPT", "REPORT"], null, []));
        Register(new ActionDef("nav.research", "Open Research Studio", "Navigation", ["RES", "RESEARCH"], null,
            [new("symbol", "symbol", false, null, "symbol")]));
        Register(new ActionDef("nav.portfolio", "Open Portfolio Ledger", "Navigation", ["PORT", "PORTFOLIO"], null, []));
        Register(new ActionDef("nav.markets", "Open Market Pulse", "Navigation", ["MKT", "PULSE"], null, []));
        Register(new ActionDef("nav.dashboard", "Open Dashboard", "Navigation", ["DASH", "DASHBOARD"], null, []));
        Register(new ActionDef("nav.ai_chat", "Open FeenBot AI Chat", "Navigation", ["FEEN", "CHAT"], "F9", []));
        Register(new ActionDef("link.set_group", "Set Active Link Group", "Linking", ["GROUP"], null,
            [new("group", "string", true, "A", "link_groups")]));
        Register(new ActionDef("link.publish", "Broadcast Ticker to Link Group", "Linking", ["GO"], null,
            [new("symbol", "symbol", true, null, "symbol"), new("group", "string", false, "A", "link_groups")]));
        Register(new ActionDef("layout.save", "Save Named Workspace", "Layout", ["SAVE"], null,
            [new("name", "string", true, "Custom Desk", "layout_name")],
            ctx => !ctx.IsFrameLocked));
        Register(new ActionDef("layout.switch", "Switch Workspace Layout", "Layout", ["WS", "DESK"], null,
            [new("name", "string", true, "Research Analyst", "layout_name")]));
        Register(new ActionDef("layout.tile", "Tile Panels 2x2", "Layout", ["TILE"], null, [],
            ctx => !ctx.IsFrameLocked));
        Register(new ActionDef("theme.direction", "Set Price Direction Palette", "Theme", ["DIR"], null,
            [new("palette", "enum", true, "GreenUp")]));
        Register(new ActionDef("panel.duplicate", "Duplicate Active Panel", "Layout", ["DUP"], null,
            [new("screenId", "string", false, null)],
            ctx => !ctx.IsFrameLocked));
    }
}

public enum ParsedCommandKind
{
    Empty,
    Action,
    Symbol,
    Help,
    Unknown
}

public sealed record ParsedCommand(
    ParsedCommandKind Kind,
    string? ActionId,
    Dictionary<string, string> BoundArgs,
    string? Symbol,
    string RawInput);

/// <summary>
/// Dual-grammar CommandParser modeled on Fincept's CommandParser.cpp:
/// - Single alphanumeric token checks ActionRegistry first, otherwise parses as Symbol
/// - Multi-token performs quote-aware greedy longest-prefix matching against action IDs &amp; aliases
/// </summary>
public sealed class CommandParser
{
    private static readonly Regex SingleSymbolRegex = new(@"^[A-Za-z0-9.\-^=_/]{1,20}$", RegexOptions.Compiled);

    public ParsedCommand Parse(string? input, ActionRegistry registry)
    {
        string raw = (input ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            return new ParsedCommand(ParsedCommandKind.Empty, null, new(), null, raw);

        if (raw == "?")
            return new ParsedCommand(ParsedCommandKind.Help, null, new(), null, raw);

        var tokens = Tokenize(raw);
        if (tokens.Count == 0)
            return new ParsedCommand(ParsedCommandKind.Empty, null, new(), null, raw);

        // Grammar 1: single token -> Action first, else Symbol
        if (tokens.Count == 1)
        {
            if (registry.TryGet(tokens[0], out var singleAction))
            {
                return new ParsedCommand(ParsedCommandKind.Action, singleAction.Id, BindDefaults(singleAction, []), null, raw);
            }

            if (SingleSymbolRegex.IsMatch(tokens[0]))
            {
                return new ParsedCommand(ParsedCommandKind.Symbol, null, new(), tokens[0].ToUpperInvariant(), raw);
            }

            return new ParsedCommand(ParsedCommandKind.Unknown, null, new(), null, raw);
        }

        // Grammar 2: greedy longest-prefix match (dot-joined ID first, then space-joined alias)
        for (int len = Math.Min(tokens.Count, 4); len >= 1; len--)
        {
            string dotCandidate = string.Join('.', tokens.Take(len));
            if (registry.TryGet(dotCandidate, out var dotMatch))
            {
                return new ParsedCommand(
                    ParsedCommandKind.Action,
                    dotMatch.Id,
                    BindDefaults(dotMatch, tokens.Skip(len).ToList()),
                    null,
                    raw);
            }

            string spaceCandidate = string.Join(' ', tokens.Take(len));
            if (registry.TryGet(spaceCandidate, out var aliasMatch))
            {
                return new ParsedCommand(
                    ParsedCommandKind.Action,
                    aliasMatch.Id,
                    BindDefaults(aliasMatch, tokens.Skip(len).ToList()),
                    null,
                    raw);
            }
        }

        return new ParsedCommand(ParsedCommandKind.Unknown, null, new(), null, raw);
    }

    private static Dictionary<string, string> BindDefaults(ActionDef action, List<string> positionalArgs)
    {
        var bound = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < action.Parameters.Count; i++)
        {
            var slot = action.Parameters[i];
            if (i < positionalArgs.Count && !string.IsNullOrWhiteSpace(positionalArgs[i]))
            {
                bound[slot.Name] = positionalArgs[i];
            }
            else if (!string.IsNullOrEmpty(slot.DefaultValue))
            {
                bound[slot.Name] = slot.DefaultValue;
            }
        }
        return bound;
    }

    public static List<string> Tokenize(string input)
    {
        var list = new List<string>();
        bool inQuotes = false;
        var current = new System.Text.StringBuilder();

        foreach (char ch in input)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0) list.Add(current.ToString());
        return list;
    }
}

public enum KeyRouteTarget
{
    FocusedWidget,
    TextOrPopup,
    NarrowPanel,
    Window,
    Shell,
    Unhandled
}

public sealed record KeyRouteInput(
    string Key,
    bool Ctrl = false,
    bool Alt = false,
    bool Meta = false,
    bool Shift = false,
    bool FocusedWidgetOverrides = false,
    bool IsTextInputFocused = false,
    bool IsItemViewOrPopupFocused = false,
    bool HasNarrowPanelBinding = false,
    bool HasWindowBinding = false,
    bool HasShellBinding = false,
    bool ScreenClaimedKey = false);

/// <summary>
/// Pure 5-rule deterministic key router modeled on Fincept's KeyRouting.h.
/// </summary>
public static class KeyRouter
{
    private static readonly Regex FunctionKeyRegex = new(@"^F([1-9]|[12][0-9]|3[0-5])$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static KeyRouteTarget Route(KeyRouteInput input)
    {
        // Rule 1: Focused widget accepting ShortcutOverride (e.g. open popup) always wins
        if (input.FocusedWidgetOverrides) return KeyRouteTarget.FocusedWidget;

        bool hasModifier = input.Ctrl || input.Alt || input.Meta;
        bool isFunctionKey = FunctionKeyRegex.IsMatch(input.Key ?? string.Empty);

        // Rule 2: Text inputs & item views/popups retain bare keys (never stolen by broad shortcuts)
        if (!hasModifier && !isFunctionKey && (input.IsTextInputFocused || input.IsItemViewOrPopupFocused))
            return KeyRouteTarget.TextOrPopup;

        // Rule 4: Modifiers (Ctrl/Alt/Meta) and F1-F35 stay shell-global unless a screen explicitly claimed the key
        if ((hasModifier || isFunctionKey) && input.HasShellBinding && !input.ScreenClaimedKey)
            return KeyRouteTarget.Shell;

        // Rule 3: Narrowest scoped shortcut wins
        if (input.HasNarrowPanelBinding) return KeyRouteTarget.NarrowPanel;
        if (input.HasWindowBinding) return KeyRouteTarget.Window;

        // Rule 5: Bare unmodified single keys are never application-global shell shortcuts
        if (!hasModifier && !isFunctionKey) return KeyRouteTarget.Unhandled;

        return input.HasShellBinding ? KeyRouteTarget.Shell : KeyRouteTarget.Unhandled;
    }
}
