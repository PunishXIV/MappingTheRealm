using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Dalamud.Plugin;
using MappingTheRealm.Navigation.Movement;
using PathResult = System.Threading.Tasks.Task<System.Collections.Generic.List<System.Numerics.Vector3>>;

namespace MappingTheRealm.Navigation;

internal sealed class LegacyNavigationIpc(NavigationSession session) : IDisposable
{
    private ShutdownPlan? registrations;

    private bool disabled;
    private readonly object sync = new();
    private bool disposed;

    internal void Start()
    {
        var ipc = Svc.PluginInterface;
        ipc.ActivePluginsChanged += PluginsChanged;
        Svc.ClientState.Login += Login;
        Refresh();
    }

    private void Login() => Refresh();

    private void PluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.AffectedInternalNames.Any(IsVnavmesh)) Refresh();
    }

    internal void Configure(string[] args)
    {
        if (args is [_, "on" or "off"])
        {
            Refresh(args[1] == "on");
        }
        else if (args.Length != 1)
        {
            Svc.Chat.Print("Usage: /mtr vnavipc [on|off]");
            return;
        }

        Svc.Chat.Print(registrations is null ? "Legacy vnavmesh IPCs are off." : "Legacy vnavmesh IPCs are on for this session.");
    }

    private void Refresh(bool? manual = null)
    {
        lock (sync)
        {
            if (disposed) return;
            if (manual.HasValue) disabled = !manual.Value;
            var ipc = Svc.PluginInterface;
            var boot = ipc.Reason == PluginLoadReason.Boot && !Svc.ClientState.IsLoggedIn && manual == null;
            if (disabled || ipc.InstalledPlugins.Any(p => IsVnavmesh(p.InternalName) &&
                    LegacyBridge.Reserved(p, p.IsLoaded, boot)))
            {
                Unbind();
                if (manual == true) Svc.Chat.Print("Disable vnavmesh before enabling the IPC bridge.");
                return;
            }
            if (registrations != null) return;

            var pending = new ShutdownPlan();
            try
            {
                Bind(pending);
                registrations = pending;
            }
            catch (Exception error)
            {
                pending.Rollback(error);
                Svc.Log.Warning(error, "Could not enable legacy vnavmesh IPCs");
                if (manual == true) Svc.Chat.Print(error.Message);
            }
        }
    }

    private void Bind(ShutdownPlan pending)
    {
        var ipc = Svc.PluginInterface;

        string Channel(string endpoint)
        {
            var name = "vnavmesh." + endpoint;
            var subscriber = ipc.GetIpcSubscriber<object>(name);
            if (subscriber.HasFunction || subscriber.HasAction)
                throw new InvalidOperationException($"{name} already has a provider.");
            return name;
        }

        void Publish<T>(T gate, Action<ShutdownPlan, T> bind) where T : class
        {
            pending.Append(LegacyBridge.Publish(gate, bind));
        }

        var territory = session.Territory;
        bool CanMove() => Svc.Framework.IsInFrameworkUpdateThread && !session.Travel.IsPathing && territory.IsCurrentMeshReady;
        Vector3? Nearest(Vector3 point, float xz, float y, bool allowUnreachable) =>
            territory.FindNearestPointOnMesh(Position(point), Extent(xz), Extent(y), allowUnreachable, openGates: true);

        Publish(ipc.GetIpcProvider<bool>(Channel("Nav.IsReady")), (life, gate) => life.PublishFunc(gate, () => territory.IsCurrentMeshReady));
        Publish(ipc.GetIpcProvider<float>(Channel("Nav.BuildProgress")), (life, gate) => life.PublishFunc(gate, () => territory.LoadTaskProgress));
        Publish(ipc.GetIpcProvider<Vector3, Vector3, bool, PathResult>(Channel("Nav.Pathfind")), (life, gate) => life.PublishFunc(gate,
            (from, to, fly) => territory.QueryPathBasic(Position(from), Position(to), fly, openGates: true)));
        Publish(ipc.GetIpcProvider<Vector3, Vector3, bool, float, PathResult>(Channel("Nav.PathfindWithTolerance")), (life, gate) => life.PublishFunc(gate,
            (from, to, fly, range) => territory.QueryPathBasic(Position(from), Position(to), fly, Extent(range), openGates: true)));
        Publish(ipc.GetIpcProvider<Vector3, Vector3, bool, Vector3, float, PathResult>(Channel("Nav.PathfindAvoid")), (life, gate) => life.PublishFunc(gate,
            (from, to, fly, center, radius) => territory.QueryPathBasic(Position(from), Position(to), fly,
                avoidCenter: Position(center), avoidRadius: Extent(radius), openGates: true)));
        Publish(ipc.GetIpcProvider<Vector3, Vector3, bool, CancellationToken, PathResult>(Channel("Nav.PathfindCancelable")), (life, gate) => life.PublishFunc(gate,
            (from, to, fly, token) => territory.QueryPathBasic(Position(from), Position(to), fly, externalCancel: token, openGates: true)));
        Publish(ipc.GetIpcProvider<bool>(Channel("Nav.PathfindInProgress")), (life, gate) => life.PublishFunc(gate, () => territory.PathfindInProgress));
        Publish(ipc.GetIpcProvider<int>(Channel("Nav.PathfindNumQueued")), (life, gate) => life.PublishFunc(gate, () => Math.Max(0, territory.Work.Searches - 1)));

        Publish(ipc.GetIpcProvider<Vector3, float, float, Vector3?>(Channel("Query.Mesh.NearestPoint")), (life, gate) => life.PublishFunc(gate,
            (point, xz, y) => Nearest(point, xz, y, true)));
        Publish(ipc.GetIpcProvider<Vector3, float, float, Vector3?>(Channel("Query.Mesh.NearestPointReachable")), (life, gate) => life.PublishFunc(gate,
            (point, xz, y) => Nearest(point, xz, y, false)));
        Publish(ipc.GetIpcProvider<Vector3, bool, float, Vector3?>(Channel("Query.Mesh.PointOnFloor")), (life, gate) => life.PublishFunc(gate,
            (point, allowUnlandable, radius) => territory.FindPointOnFloor(Position(point), Extent(radius), allowUnlandable, allowUnlandable, openGates: true)));
        Publish(ipc.GetIpcProvider<Vector3?>(Channel("Query.Mesh.FlagToPoint")), (life, gate) => life.PublishFunc(gate,
            () => MapUtils.ReadMapFlag() is { } flag && flag.Territory == Svc.ClientState.TerritoryType
                ? territory.FindMapDestinationFloor(flag.Position, openGates: true) : null));

        var move = ipc.GetIpcProvider<List<Vector3>, bool, object>(Channel("Path.MoveTo"));
        Publish(move, (life, gate) =>
        {
            gate.RegisterAction((points, fly) =>
            {
                NavigationRecording.Active?.Record("IPC Path.MoveTo", $"fly={fly} count={points.Count} goal={points.LastOrDefault()}",
                    ipcCaller: gate.GetContext()?.SourcePlugin?.InternalName);
                if (!CanMove()) throw new InvalidOperationException("Local movement is unavailable.");
                var route = points.ConvertAll(p => new Waypoint(Position(p)));
                if (route.Count > 0 && Svc.Objects.LocalPlayer is { } player &&
                    LegacyBridge.NeedsDropPlan(fly, route.Count, player.Position.Y, route[0].Position.Y))
                {
                    session.Movement.Stop();
                    if (session.Movement.DropTo(route[0].Position)) return;
                }
                else if (session.Movement.FollowDirect(route, !fly)) return;
                throw new InvalidOperationException("Local movement is unavailable.");
            });
            life.Append(gate.UnregisterAction);
        });
        Publish(ipc.GetIpcProvider<object>(Channel("Path.Stop")), (life, gate) => life.PublishAction(gate, () =>
        {
            NavigationRecording.Active?.Record("IPC Path.Stop", ipcCaller: gate.GetContext()?.SourcePlugin?.InternalName);
            if (Svc.Framework.IsInFrameworkUpdateThread && !session.Travel.IsPathing)
                session.Movement.Stop();
        }));
        bool PathRunning() => session.Follower.Waypoints.Count != 0;
        Publish(ipc.GetIpcProvider<bool>(Channel("Path.IsRunning")), (life, gate) => life.PublishFunc(gate, PathRunning));
        Publish(ipc.GetIpcProvider<int>(Channel("Path.NumWaypoints")), (life, gate) => life.PublishFunc(gate, () => session.Follower.Waypoints.Count));
        Publish(ipc.GetIpcProvider<List<Vector3>>(Channel("Path.ListWaypoints")), (life, gate) => life.PublishFunc(gate,
            () => session.Follower.Waypoints.Select(point => point.Position).ToList()));
        Publish(ipc.GetIpcProvider<Vector3, bool, bool>(Channel("SimpleMove.PathfindAndMoveTo")), (life, gate) => life.PublishFunc(gate,
            (point, fly) => PlanMove(point, fly, null, gate.GetContext()?.SourcePlugin?.InternalName)));
        Publish(ipc.GetIpcProvider<Vector3, bool, float, bool>(Channel("SimpleMove.PathfindAndMoveCloseTo")), (life, gate) => life.PublishFunc(gate,
            (point, fly, range) => PlanMove(point, fly, range, gate.GetContext()?.SourcePlugin?.InternalName)));
        bool PlanMove(Vector3 point, bool fly, float? range, string? caller)
        {
            var accepted = CanMove() && session.Movement.MoveTo(Position(point), fly, range.HasValue ? Extent(range.Value) : 0, openGates: true);
            NavigationRecording.Active?.Record("IPC SimpleMove", $"{point} fly={fly} range={range} accepted={accepted}", ipcCaller: caller);
            return accepted;
        }
        Publish(ipc.GetIpcProvider<bool>(Channel("SimpleMove.PathfindInProgress")), (life, gate) => life.PublishFunc(gate, () => session.Movement.TaskInProgress));

        const string pathTag = "vnav.PathIsRunning";
        var running = ipc.GetOrCreateData<bool[]>(pathTag, () => [false]);
        pending.Prepend(() => ipc.RelinquishData(pathTag));
        void UpdatePath(Dalamud.Plugin.Services.IFramework _) => running[0] = PathRunning();
        UpdatePath(Svc.Framework);
        Svc.Framework.Update += UpdatePath;
        pending.Prepend(() =>
        {
            Svc.Framework.Update -= UpdatePath;
            running[0] = false;
        });
    }

    internal static bool IsVnavmeshLoaded(IDalamudPluginInterface dalamud) =>
        dalamud.InstalledPlugins.Any(plugin => plugin.IsLoaded && IsVnavmesh(plugin.InternalName));

    private static bool IsVnavmesh(string name) => string.Equals(name, "vnavmesh", StringComparison.OrdinalIgnoreCase);

    private static Vector3 Position(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z)
        ? point : throw new ArgumentOutOfRangeException(nameof(point));

    private static float Extent(float range) => float.IsFinite(range) && range >= 0
        ? range : throw new ArgumentOutOfRangeException(nameof(range));

    public void Dispose()
    {
        Svc.PluginInterface.ActivePluginsChanged -= PluginsChanged;
        Svc.ClientState.Login -= Login;
        lock (sync)
        {
            disposed = true;
            Unbind();
        }
    }

    private void Unbind() => Interlocked.Exchange(ref registrations, null)?.Dispose();
}
