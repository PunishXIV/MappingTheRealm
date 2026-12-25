using System;
using Dalamud.Interface;

namespace MappingTheRealm.Navigation.TravelUI;

internal sealed class NavItem(string name, FontAwesomeIcon icon, Action draw, Action? inspector = null, string? inspectorTitle = null)
{
    private readonly string key = name;
    public string Name => L.T(key);
    public readonly string IconText = icon.ToIconString();
    public readonly Action Draw = draw;
    public readonly Action? Inspector = inspector;
    public readonly string InspectorTitle = inspectorTitle ?? name;
    public bool Hidden { get; init; }
    public string Id { get; private set; } = name;
    public NavCategory Category { get; private set; } = null!;
    public int Tint { get; private set; }

    internal void Place(NavCategory category, int index)
    {
        Category = category;
        Id = category.Name + "/" + key;
        Tint = index;
    }
}

internal sealed class NavCategory
{
    public readonly string Name;
    public readonly NavItem[] Items;
    public NavItem Last;

    public NavCategory(string name, NavItem[] items)
    {
        Name = name;
        Items = items;
        Last = items[0];
        for (var i = 0; i < items.Length; i++)
            items[i].Place(this, i);
    }
}
