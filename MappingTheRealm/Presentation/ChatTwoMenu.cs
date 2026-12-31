using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc.Exceptions;

namespace MappingTheRealm.Navigation;

internal sealed class ChatTwoMenu : IDisposable
{
    private readonly Action dispose;
    private string? registration;

    internal ChatTwoMenu(IDalamudPluginInterface plugin, MapTools tools)
    {
        var register = plugin.GetIpcSubscriber<string>("ChatTwo.Register");
        var unregister = plugin.GetIpcSubscriber<string, object?>("ChatTwo.Unregister");
        var available = plugin.GetIpcSubscriber<object?>("ChatTwo.Available");
        var invoke = plugin.GetIpcSubscriber<string, PlayerPayload?, ulong, Payload?, SeString?, SeString?, object?>("ChatTwo.Invoke");
        void Register()
        {
            registration = null;
            try
            {
                registration = register.InvokeFunc();
                Svc.Log.Information("Registered ChatTwo map link integration.");
            }
            catch (IpcNotReadyError) { }
        }

        void Draw(string id, PlayerPayload? sender, ulong contentId, Payload? payload, SeString? senderText, SeString? message)
        {
            if (id != registration || !tools.ChatTwoEnabled || Svc.Objects.LocalPlayer == null) return;
            if (payload is MapLinkPayload clicked)
                Link(clicked, 0);
            else if (message != null)
            {
                int index = 0;
                foreach (var link in message.Payloads.OfType<MapLinkPayload>())
                    Link(link, index++);
            }
        }

        void Link(MapLinkPayload link, int index)
        {
            var territory = link.TerritoryType.RowId;
            var map = link.Map.RowId;
            if (territory == 0 || map == 0 || !link.Map.IsValid || !link.TerritoryType.IsValid) return;
            var label = $"{TravelTerritories.TerritoryName(territory)} {link.CoordinateString}";
            if (ImGui.MenuItem(L.F($"Travel with MTR to {label}") + $"##mtrGo{index}"))
                tools.OpenLink(territory, map, link.RawX, link.RawY, true);
            if (ImGui.MenuItem(L.F($"Inspect with MTR at {label}") + $"##mtrInspect{index}"))
                tools.OpenLink(territory, map, link.RawX, link.RawY, false);
        }

        dispose = () =>
        {
            available.Unsubscribe(Register);
            invoke.Unsubscribe(Draw);
            if (registration == null) return;
            try { unregister.InvokeAction(registration); }
            catch (IpcNotReadyError) { }
            registration = null;
        };
        invoke.Subscribe(Draw);
        available.Subscribe(Register);
        Register();
    }

    public void Dispose() => dispose();
}
