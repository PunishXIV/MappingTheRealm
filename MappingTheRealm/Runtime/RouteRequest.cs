using MappingTheRealm.Scene;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal enum WalkGoal { Destination, AvoidCircle, Interaction, WithinRange }
internal enum WaterLeg { None, Dive, Surface, Underwater }

internal readonly record struct RouteRequest(Vector3 From, Vector3 To, bool Flying, float Range,
    Vector3? AvoidCenter, float AvoidRadius, uint ExitRangeId, bool Interaction)
{
    internal bool AirborneStart { get; init; }
    internal bool Precise { get; init; }
    internal bool ApproachGate { get; init; }
    internal bool OpenGates { get; init; }
    internal float InteractionHeight { get; init; } = 4f;
    internal WalkGoal Goal => AvoidRadius > 0 && AvoidCenter.HasValue ? WalkGoal.AvoidCircle
        : Interaction ? WalkGoal.Interaction
        : Range > 0 ? WalkGoal.WithinRange
        : WalkGoal.Destination;

    internal WaterLeg Water(DiveRanges? ranges, bool hasVolume)
    {
        if (ranges is not { Count: > 0 }) return WaterLeg.None;

        if (Flying)
        {
            if (ExitRangeId != 0 || !(AvoidRadius <= 0)) return WaterLeg.None;
        }
        else if (!hasVolume || Goal != WalkGoal.Destination || !(Range <= 0))
            return WaterLeg.None;

        bool start = ranges.Divable(From);
        bool end = ranges.Divable(To);
        if (start != end && ranges.IsSubmergedLand(start ? To : From))
            return WaterLeg.None;
        if (start != end) return end ? WaterLeg.Dive : WaterLeg.Surface;
        return start ? WaterLeg.Underwater : WaterLeg.None;
    }
}
