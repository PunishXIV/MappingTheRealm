using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace MappingTheRealm.Navigation.NavVolume;

public partial class VoxelPathfind
{
    public VoxelPathfind(VoxelMap volume, IReadOnlyList<(Vector3 Start, Vector3 End)>? links = null, IReadOnlyList<ExitBox>? exits = null,
        IReadOnlyList<OneWaySheet>? sheets = null) : this(volume, links, exits, sheets, Svc.Log) { }

    internal VoxelPathfind(VoxelMap volume, IReadOnlyList<(Vector3 Start, Vector3 End)>? links, IReadOnlyList<ExitBox>? exits,
        IReadOnlyList<OneWaySheet>? sheets, IPluginLog log)
        : this(volume, links, exits, sheets, new Random(), (level, message) =>
        {
            switch (level)
            {
                case TraceLevel.Error: log.Error(message); break;
                case TraceLevel.Warning: log.Warning(message); break;
                default: log.Debug(message); break;
            }
        }) { }
}
