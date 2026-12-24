using System;

namespace MappingTheRealm.Navigation;

[Flags]
public enum WaypointKind
{
    None = 0,
    Warp = 0x01,
    ClientPath = 0x02,
    Shortcut = 0x04,
    Endpoint = 0x10,
    ClientPathEnd = ClientPath | Endpoint,
    Dive = 0x20,
    Surface = 0x21,
    Unlandable = 0x3E,
    Default = 0x3F
}
