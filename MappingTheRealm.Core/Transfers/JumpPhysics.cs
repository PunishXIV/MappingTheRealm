namespace MappingTheRealm.Transfers;

public sealed record JumpPhysics(
    float Gravity = 30f,
    float JumpSpeed = 10.4f,
    float WindUp = 0.0664f,
    float AirDeceleration = 0.015f,
    float RunAcceleration = 30f,
    float BlockedSpeedScale = 0.9f,
    float WalkOffSpeedScale = 0.75f,
    float RunSpeed = 6f,
    float MaxFallSpeed = 25.1f)
{
    public const float SprintSpeed = 7.8f;

    public float Apex => JumpSpeed * JumpSpeed / (2 * Gravity);

    public float Height(float tau, float vy0)
    {
        var capped = (vy0 + MaxFallSpeed) / Gravity;
        return tau <= capped
            ? vy0 * tau - 0.5f * Gravity * tau * tau
            : vy0 * capped - 0.5f * Gravity * capped * capped - MaxFallSpeed * (tau - capped);
    }

    public float FallTime(float vy0, float dh)
    {
        var discriminant = vy0 * vy0 - 2 * Gravity * dh;
        if (discriminant < 0)
            return -1;
        var capped = (vy0 + MaxFallSpeed) / Gravity;
        var free = (vy0 + MathF.Sqrt(discriminant)) / Gravity;
        return free <= capped ? free : capped + (Height(capped, vy0) - dh) / MaxFallSpeed;
    }
}
