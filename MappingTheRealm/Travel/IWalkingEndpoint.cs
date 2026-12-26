namespace MappingTheRealm;

internal interface IWalkingEndpoint
{
    bool HasMeasuredGroundEnd { get; }
    bool EndsWithTransfer { get; }
}
