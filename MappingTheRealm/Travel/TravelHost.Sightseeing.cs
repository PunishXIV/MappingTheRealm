using System;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using MappingTheRealm.Navigation;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    internal Task<bool> UnlockVistasAsync(DiscoveryDestination[] shown, Action<string> status)
    {
        var character = Svc.PlayerState.ContentId;
        var batch = new SightseeingBatch(shown);

        unsafe bool Complete(DiscoveryDestination vista)
        {
            var state = PlayerState.Instance();
            if (state == null || Svc.Objects.LocalPlayer == null || character == 0 || Svc.PlayerState.ContentId != character)
                throw new InvalidOperationException("The original character is no longer available.");
            return state->IsAdventureComplete(vista.Id & 0xFFFF);
        }

        static unsafe bool Open(DiscoveryDestination vista)
        {
            var weather = WeatherManager.Instance();
            if (vista.WeatherId != 0 && weather == null) return false;
            var now = (int)(SightseeingWindow.EorzeaMinutes(Framework.GetServerTime()) % 1440);
            return SightseeingWindow.Evaluate(vista, now, vista.WeatherId == 0 ? [] :
                [weather->GetWeatherForDaytime((ushort)vista.Territory, 0)]).Open;
        }

        return RunRouteAsync(UiOwner, "Unlock shown vistas", $"{shown.Length} vistas", async (nav, token) =>
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var next = await Svc.Framework.RunOnFrameworkThread(() => batch.Next(Complete, Open)).WaitAsync(token);
                if (batch.Pending == 0)
                {
                    status(batch.Progress);
                    return true;
                }
                if (next == null)
                {
                    status($"{batch.Progress} · Waiting for time or weather");
                    await Task.Delay(2000, token);
                    continue;
                }

                status($"{batch.Progress} · Visiting {next.Name}");
                nav.RecordRouteActivity("Visiting vista", next.Name);
                try
                {
                    if (await nav.VisitVistaAsync(next, token, () => !Complete(next) && Open(next)))
                    {
                        for (int i = 0; i < 10; i++)
                        {
                            await Task.Delay(500, token);
                            if (await Svc.Framework.RunOnFrameworkThread(() => Complete(next)).WaitAsync(token)) break;
                        }
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or TimeoutException && !token.IsCancellationRequested)
                {
                    nav.RecordRouteActivity($"Could not visit {next.Name}", error.Message);
                    await nav.StopRouteAsync(token);
                }
                if (await Svc.Framework.RunOnFrameworkThread(() => !Complete(next) && Open(next)).WaitAsync(token))
                    batch.Missed(next);
            }
        }, movementOptions: null);
    }
}
