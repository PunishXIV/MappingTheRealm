using Dalamud.Game.ClientState.Conditions;
using MappingTheRealm.Navigation.Movement;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal sealed class NavigationRecording : IDisposable
{
    internal static volatile TravelReport? Active;
    private StreamWriter? frames;
    private string file = "";
    private Task<string>? export;
    private object? lastPath;
    private string? lastKey;
    private string? error;

    internal bool Saving => export is { IsCompleted: false };
    internal string? SavedPath => export is { IsCompletedSuccessfully: true } ? export.Result : null;
    internal string Status => error ?? (Active is { } report
        ? $"Recording {TimeSpan.FromMilliseconds(report.ElapsedMs):hh\\:mm\\:ss}"
        : export == null ? "Ready" : export.IsCompletedSuccessfully ? "Replay saved"
        : export.Exception?.GetBaseException().Message ?? "Saving replay...");

    internal void Start(TravelHost travel)
    {
        if (Active != null || Saving) return;
        try
        {
            export = null;
            var directory = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "replays");
            Directory.CreateDirectory(directory);
            file = Path.Combine(directory, $"navigation-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.csv");
            frames = new StreamWriter(File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
                System.Text.Encoding.UTF8, 65536);
            frames.WriteLine("ms,dt,territory,map,x,y,z,yaw,hp,combat,jumping,sprint,otherInput,planning,remaining,next,aimX,aimY,aimZ,scale,walking,transfer,recovery");
            lastPath = lastKey = error = null;
            Active = new TravelReport("Navigation recording", "Manual", $"T{Svc.ClientState.TerritoryType}", "Session")
            {
                Settings = Settings.WorldTravelConfig.Replay.Capture()
            };
            Active.Record("Recording started");
            if (travel.LatestReport is { } route && route.Read().Active)
                Active.ObserveRoute(route);
        }
        catch (Exception ex) { Failed(ex); }
    }

    internal void Sample(NavigationSession session, TimeSpan delta)
    {
        if (Active is not { } report) return;
        try
        {
            var zone = Svc.ClientState.TerritoryType;
            if (session.Travel.IsPathing && session.Travel.LatestReport?.Settings is { } settings)
                report.Settings = settings;
            var map = Svc.ClientState.MapId;
            if (lastKey != session.Territory.CurrentKey)
            {
                lastKey = session.Territory.CurrentKey;
                report.RecordZone($"T{zone} {lastKey}");
                lastPath = null;
            }
            if (Svc.Objects.LocalPlayer is not { } player) return;
            var follower = session.Follower;
            var cursor = follower.Cursor;
            var p = player.Position;
            var frame = new MotionFrame(p, player.Address, delta, 0);
            var changed = cursor.Source != lastPath;
            lastPath = cursor.Source;
            var mode = Svc.Condition[ConditionFlag.InFlight] ? "Flight" : Svc.Condition[ConditionFlag.Diving] ? "Dive" :
                Svc.Condition[ConditionFlag.Swimming] ? "Swim" : Svc.Condition[ConditionFlag.Mounted] ? "Mounted" : "Foot";
            if (changed)
            {
                report.Record("Follower route", $"{cursor.Count} remaining");
                foreach (var point in cursor.Source)
                    if (point.Transfer is { } transfer)
                        report.Record("Transfer", $"{point.Position} -> {transfer.Landing} {transfer.Plan}");
            }
            report.Sample(zone, map, p, player.Rotation, mode, cursor.Index,
                changed ? cursor.Source.Select(w => w.Position).ToArray() : null);
            var (aim, scale, walking) = follower.RecordedInput;
            var recovery = follower.RecoveryStatus.Replace("\"", "\"\"");
            frames!.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{report.ElapsedMs},{delta.TotalSeconds:F5},{zone},{map},{p.X},{p.Y},{p.Z},{player.Rotation},{player.CurrentHp}," +
                $"{Svc.Condition[ConditionFlag.InCombat]},{frame.Jumping},{frame.Sprinting},{follower.OtherInput},{session.Movement.TaskInProgress}," +
                $"{cursor.Count},{cursor.Index},{aim.X},{aim.Y},{aim.Z},{scale},{walking},{follower.TransferStatus},\"{recovery}\""));
        }
        catch (Exception ex) { Failed(ex); }
    }

    private void Failed(Exception ex)
    {
        Active = null;
        error = ex.Message;
        Svc.Log.Error(ex, "Navigation recording stopped");
        try { frames?.Dispose(); } catch (IOException) { }
        frames = null;
    }

    internal void Stop(bool unloading = false)
    {
        if (Active is not { } report) return;
        Active = null;
        try
        {
            frames!.Dispose();
            frames = null;
            report.Finish(unloading ? "Plugin unloaded" : "Recording stopped");
            export = Save(report, file, unloading);
        }
        catch (Exception ex) { Failed(ex); }
    }

    private static async Task<string> Save(TravelReport report, string csv, bool unloading)
    {
        var result = await report.ExportAsync(Path.GetDirectoryName(csv)!,
            unloading ? _ => Task.FromResult<TravelReport.ReplayMap?>(null) : ZoneMapView.ExportMap, csv).ConfigureAwait(false);
        File.Delete(csv);
        return result;
    }

    public void Dispose() => Stop(unloading: true);
}
