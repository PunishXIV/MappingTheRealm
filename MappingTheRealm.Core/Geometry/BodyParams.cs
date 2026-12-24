namespace MappingTheRealm.Geometry;

public sealed record BodyParams(
    float Radius = 0.5f,
    float CenterHeight = 1.01f,
    float StepHeight = 0.51f,
    double MaxSlope = 0.9615)
{
    public double CosMaxSlope => Math.Cos(MaxSlope);
}
