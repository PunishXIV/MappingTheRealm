using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal sealed class RouteEditorGesture
{
    internal int Selected { get; set; } = -1;
    internal int Index { get; private set; } = -1;
    internal bool Pressed => Index >= 0;
    internal bool Moving => Pressed && Selected == Index;
    internal bool Dragging { get; private set; }
    private Vector2 press, offset;

    internal void Begin(int pin, int insert, Vector2 mouse, Vector2 center, bool append)
    {
        Selected = pin;
        Index = pin >= 0 ? pin : insert;
        press = mouse;
        offset = pin >= 0 ? center - mouse : Vector2.Zero;
        Dragging = append && pin < 0;
    }

    internal Vector2 Update(Vector2 mouse, float threshold)
    {
        Dragging |= Pressed && Vector2.DistanceSquared(mouse, press) >= threshold * threshold;
        return mouse + offset;
    }

    internal void End()
    {
        Index = -1;
        Dragging = false;
    }

    internal void Clear()
    {
        End();
        Selected = -1;
    }

    internal void Placed(int index, bool move)
    {
        if (!Pressed) Selected = index;
        else if (!move)
        {
            if (Index >= index) Index++;
            if (Selected >= index) Selected++;
        }
    }

    internal bool Reorder(List<Vector3> stops, int from, int to)
    {
        if (from == to || (uint)from >= stops.Count || (uint)to >= stops.Count) return false;
        End();
        var stop = stops[from];
        stops.RemoveAt(from);
        stops.Insert(to, stop);
        Selected = to;
        return true;
    }

    internal void Removed(int index)
    {
        End();
        if (Selected == index) Selected = -1;
        else if (Selected > index) Selected--;
    }
}
