using System;
using System.Numerics;

namespace MappingTheRealm.Navigation;

[Serializable]
public sealed class UiLayout
{
    public int Version { get; set; }
    public string Theme { get; set; } = "Punish";
    public CustomTheme? CustomTheme { get; set; }
    public string ActivePage { get; set; } = string.Empty;
    public bool ShowInspector { get; set; } = true;
    public float InspectorWidth { get; set; } = 280;
    public bool HudCollapsed { get; set; }
}

[Serializable]
public sealed class CustomTheme
{
    public ThemeColor Background { get; set; } = new();
    public ThemeColor Bars { get; set; } = new();
    public ThemeColor Panels { get; set; } = new();
    public ThemeColor Borders { get; set; } = new();
    public ThemeColor Accent { get; set; } = new();
    public ThemeColor Icons { get; set; } = new();
    public ThemeColor Route { get; set; } = new();
    public ThemeColor Controls { get; set; } = new();
    public ThemeColor Text { get; set; } = new();
    public ThemeColor Success { get; set; } = new();
    public ThemeColor Warning { get; set; } = new();
    public ThemeColor Danger { get; set; } = new();
    public float Rounding { get; set; } = 3;
}

[Serializable]
public sealed class ThemeColor
{
    public Vector4 Color { get; set; } = Vector4.One;
    public bool Pride { get; set; }
}
