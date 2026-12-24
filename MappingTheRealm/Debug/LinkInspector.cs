using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal sealed class LinkInspector(TerritoryMap map, WorldOverlay overlay)
{
    private readonly InspectorTree tree = new();

    internal void Draw()
    {
        var links = map.Links;
        using var root = tree.Node($"Links ({links.Count})###links");
        if (root.Hovered || (root.Opened && root.Selected))
            foreach (var link in links)
                Highlight(link);

        if (!root.Opened)
            return;
        for (int i = 0; i < links.Count; i++)
        {
            var (start, end) = links[i];
            if (tree.Item($"{start} -> {end}###link{i}").Highlighted)
                Highlight((start, end));
        }
    }

    private void Highlight((Vector3 Start, Vector3 End) link)
    {
        const uint green = 0xFF00FF00;
        overlay.DrawWorldPointFilled(link.Start, 5, green);
        overlay.DrawWorldLine(link.Start, link.End, green, 2);
        overlay.DrawWorldArrowPoint(link.End, link.Start, 40, green, 2);
    }
}
