#nullable enable

using FeenQR.Core.Terminal;

namespace Client.Services;

/// <summary>
/// Scoped UI shell state uniting semantic ThemeTokens, ReportInboxState, and CommandPalette visibility.
/// </summary>
public enum UiSkin { Default, Obsidian }

public sealed class TerminalShellState
{
    /// <summary>Visual skin. Obsidian = black + Bloomberg-orange theme borrowed from the v3 experiment.</summary>
    public UiSkin Skin { get; private set; } = UiSkin.Default;
    public void SetSkin(UiSkin skin)
    {
        Skin = skin;
        OnChange?.Invoke();
    }

    public bool IsDark { get; private set; } = true;
    public DirectionPalette Direction { get; private set; } = DirectionPalette.GreenUp;
    public DensityMode Density { get; private set; } = DensityMode.Default;
    public bool CommandPaletteOpen { get; private set; }
    public SymbolGroup ActiveGroup { get; private set; } = SymbolGroup.A;

    public ReportInboxState ReportInbox { get; } = new();

    public SemanticThemeTokens CurrentTokens => ThemeTokenResolver.Resolve(IsDark, Direction, Density);
    public string CssVariablesStyle =>
        ThemeTokenResolver.ToCssVariables(CurrentTokens) +
        (Skin == UiSkin.Obsidian && IsDark
            ? "--feen-bg:#000000;--feen-surface:#0a0a0a;--feen-border:#242424;--feen-text:#e6e6e6;--feen-muted:#8a8f98;--feen-accent:#ff9800;"
            : "--feen-accent:#f59e0b;");

    public event Action? OnChange;

    public void SetDark(bool isDark)
    {
        IsDark = isDark;
        OnChange?.Invoke();
    }

    public void ToggleDark() => SetDark(!IsDark);

    public void SetDirection(DirectionPalette direction)
    {
        Direction = direction;
        OnChange?.Invoke();
    }

    public void SetDensity(DensityMode density)
    {
        Density = density;
        OnChange?.Invoke();
    }

    public void SetActiveGroup(SymbolGroup group)
    {
        ActiveGroup = group;
        OnChange?.Invoke();
    }

    public void OpenCommandPalette()
    {
        CommandPaletteOpen = true;
        OnChange?.Invoke();
    }

    public void CloseCommandPalette()
    {
        if (!CommandPaletteOpen) return;
        CommandPaletteOpen = false;
        OnChange?.Invoke();
    }
}
