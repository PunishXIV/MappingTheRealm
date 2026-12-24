using Dalamud.Game.Text;
using Dalamud.Plugin;
using System;
using System.Diagnostics;
using System.Threading;

namespace MappingTheRealm.Navigation;

public sealed class Plugin : IDalamudPlugin
{
    private readonly ShutdownPlan shutdown = new();
    private readonly NavigationSession navigation;
    private readonly RealmWindow window;

    public Plugin(IDalamudPluginInterface dalamud)
    {
        var allocatedAtLoad = GC.GetTotalAllocatedBytes(false);
        var initAllocated = GC.GetAllocatedBytesForCurrentThread();
        var initStart = Stopwatch.GetTimestamp();
        GameBindings.Initialize(dalamud);
        StartupCompilation.Schedule(dalamud.IsDev);
        try
        {
            var storage = shutdown.Own(new NavigationStorage(dalamud));
            navigation = shutdown.Own(new NavigationSession(dalamud, storage));
            window = shutdown.Own(new RealmWindow(dalamud, navigation));
            shutdown.Own(new RealmCommands(navigation, window, allocatedAtLoad));
            Svc.Framework.Update += navigation.Update;
            shutdown.Prepend(() => Svc.Framework.Update -= navigation.Update);
            shutdown.Prepend(navigation.Travel.StopActiveRoute);
            WarnAboutVnavmesh(dalamud);
            Svc.Log.Information($"Plugin init allocated {(GC.GetAllocatedBytesForCurrentThread() - initAllocated) / 1048576.0:F1} MB in {Stopwatch.GetElapsedTime(initStart).TotalMilliseconds:F0} ms");
        }
        catch (Exception error)
        {
            shutdown.Rollback(error);
            throw;
        }
    }

    private void WarnAboutVnavmesh(IDalamudPluginInterface dalamud)
    {
        int warned = 0;
        if (dalamud.Reason == PluginLoadReason.Boot)
        {
            dalamud.ActivePluginsChanged += OnPluginsChanged;
            shutdown.Prepend(() => dalamud.ActivePluginsChanged -= OnPluginsChanged);
        }
        if (!Svc.ClientState.IsLoggedIn)
        {
            Svc.ClientState.Login += Check;
            shutdown.Prepend(() => Svc.ClientState.Login -= Check);
        }
        Check();

        void OnPluginsChanged(IActivePluginsChangedEventArgs _) => Check();

        void Check()
        {
            if (!Svc.ClientState.IsLoggedIn || Volatile.Read(ref warned) != 0 ||
                !LegacyNavigationIpc.IsVnavmeshLoaded(dalamud) || Interlocked.Exchange(ref warned, 1) != 0)
                return;
            Svc.Chat.Print(new XivChatEntry
            {
                Type = XivChatType.Echo,
                Message = "MappingTheRealm: You still have vnavmesh installed and enabled, it may be obsolete. Tell your favourite plugin developers to transition to MTR!"
            });
        }
    }

    public void Dispose() => shutdown.Dispose();
}
