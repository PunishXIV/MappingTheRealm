using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using MappingTheRealm.Navigation.TravelUI;
using System;

namespace MappingTheRealm.Navigation;

internal sealed class RealmWindow : IDisposable
{
    private readonly ShutdownPlan shutdown = new();
    private readonly WindowSystem windows = new("MappingTheRealm");
    private readonly GameFishingMap gameFishingMap;
    private readonly MapTools tools;
    private readonly QuestGuideButton questGuide;
    private readonly GuidedTravel guide;
    private readonly NavigationActivity activity;
    private readonly StatusHud hud;
    private readonly PreferencesPanel preferences;
    internal MainWindow Main { get; }
    internal DestinationSearch Search { get; }
    internal WorldTravelUI Travel { get; }

    internal RealmWindow(IDalamudPluginInterface plugin, NavigationSession session)
    {
        try
        {
            Travel = new(session.Travel, session.Territory, session.Stop);
            shutdown.Append(Travel.Dispose);
            shutdown.Append(() => Main?.Dispose());
            var fishingMap = new FishingMapWindow(session.Ground, session.TravelToFishingStand);
            guide = session.Guide;
            questGuide = new(guide, Travel);
            tools = new(session,Travel,questGuide);
            shutdown.Prepend(tools.Cancel);
            windows.AddWindow(tools);
            var chatTwo = new ChatTwoMenu(plugin, tools);
            shutdown.Prepend(chatTwo.Dispose);
            Svc.ContextMenu.OnMenuOpened += tools.Menu;
            shutdown.Prepend(() => Svc.ContextMenu.OnMenuOpened -= tools.Menu);
            gameFishingMap = new(session, Travel, tools);
            shutdown.Prepend(gameFishingMap.CancelPending);
            activity = new(session);
            Search = new(session);
            preferences = new(session, Search);
            Main = new(session, Travel, fishingMap, tools, activity, preferences);
            hud = new(session, activity, session.Travel.Shared.Layout, session.Stop, Open, Main.OpenZoneManagement, Main.SaveLayout);
            session.NavigationStopped += CancelPending;
            shutdown.Prepend(() => session.NavigationStopped -= CancelPending);
            Main.IsOpen = plugin.IsDev && !Main.Setup.IsOpen;
            windows.AddWindow(Search);
            windows.AddWindow(Main);
            windows.AddWindow(Main.Setup);
            windows.AddWindow(fishingMap);
            windows.AddWindow(hud);
            shutdown.Prepend(hud.RemoveDtr);
            shutdown.Prepend(UiFonts.Dispose);
            shutdown.Prepend(windows.RemoveAllWindows);
            plugin.UiBuilder.Draw += Draw;
            shutdown.Prepend(() => plugin.UiBuilder.Draw -= Draw);
            plugin.UiBuilder.OpenMainUi += Open;
            shutdown.Prepend(() => plugin.UiBuilder.OpenMainUi -= Open);
            plugin.UiBuilder.OpenConfigUi += Open;
            shutdown.Prepend(() => plugin.UiBuilder.OpenConfigUi -= Open);
        }
        catch (Exception error)
        {
            shutdown.Rollback(error);
            throw;
        }
    }

    private void CancelPending()
    {
        questGuide.CancelPending();
        gameFishingMap.CancelPending();
        tools.Cancel();
        Main.ClearPlanner();
        Travel.CancelPreviews();
    }

    private void Open() => Main.OpenFromMenu();

    private void Draw()
    {
        Main.StartFrame();
        try
        {
            preferences.Update(Main.EditingShortcuts);
            activity.Update();
            questGuide.Draw();
            guide.Draw();
            gameFishingMap.Draw();
            windows.Draw();
            preferences.Dialogs.Draw();
        }
        finally { Main.EndFrame(); }
    }

    public void Dispose() => shutdown.Dispose();
}
