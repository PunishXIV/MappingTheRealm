using MappingTheRealm.Geometry;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Transfers;

internal sealed class TransferTrace(BodyQueries body)
{
    private readonly BodyQueries crossings = body.ForReplay();
    private readonly List<ReplayFrame> frames = [];

    internal bool HasFrames => frames.Count != 0;

    internal List<ReplayFrame> Reset()
    {
        frames.Clear();
        return frames;
    }

    internal bool PassesOnFoot(Vector3 landing, float tolerance)
    {
        foreach (ref readonly var frame in CollectionsMarshal.AsSpan(frames))
            if (!frame.Airborne && Vector3.Distance(frame.Feet, landing) <= tolerance)
                return true;
        return false;
    }

    internal bool LeavesSolid(Vector3? landing)
    {
        ReadOnlySpan<ReplayFrame> path = CollectionsMarshal.AsSpan(frames);
        if (path.IsEmpty)
            return false;

        var previous = path[0].Feet;
        foreach (ref readonly var frame in path[1..])
        {
            if (crossings.CrossesBackFace(previous, frame.Feet))
                return true;
            previous = frame.Feet;
        }
        return landing is { } end && crossings.CrossesBackFace(previous, end);
    }
}
