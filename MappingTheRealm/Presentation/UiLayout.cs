using System;

namespace MappingTheRealm.Navigation;

[Serializable]
public sealed class UiLayout
{
    public int Version { get; set; }
    public string Theme { get; set; } = "Punish";
    public string ActivePage { get; set; } = string.Empty;
    public bool ShowInspector { get; set; } = true;
    public float InspectorWidth { get; set; } = 280;
    public bool HudCollapsed { get; set; }
}
