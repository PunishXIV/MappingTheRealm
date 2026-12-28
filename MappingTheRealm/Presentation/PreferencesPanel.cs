using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.UI;
using static MappingTheRealm.Navigation.L;

namespace MappingTheRealm.Navigation;

internal sealed class PreferencesPanel(NavigationSession session, DestinationSearch search)
{
    internal readonly FileDialogManager Dialogs = new();
    private MappingPluginConfiguration Config => session.Travel.Shared;
    private const int Find = -1, Stop = -2, Toggle = -3, Flag = -4, AddressBook = -5, Pick = -16;
    private static readonly Dictionary<int, string> Actions = new()
    {
        [Find] = "Quick search", [Stop] = "Stop", [Toggle] = "Toggle MTR", [Flag] = "Travel to map flag",
        [Pick] = "Pick destination and go",
        [AddressBook] = "Travel/Address book", [-6] = "Navigation/Route planner", [-7] = "Navigation/Zone management",
        [-8] = "Travel/Fishing", [-9] = "Travel/Sightseeing", [-10] = "Travel/Aether currents",
        [-11] = "Travel/World Visit", [-12] = "Travel/Transport network", [-13] = "Travel/Unlocks",
        [-14] = "Travel/Exploration", [-15] = "Travel/Overview"
    };
    internal Action<string?>? ShowPage;
    internal Action? PickAndGo;
    private int? listening;
    private string? conflict;
    private string? folderError;
    private void Save() => Svc.PluginInterface.SavePluginConfig(Config);

    internal void DrawLanguage()
    {
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.55f);
        using (var language = ImRaii.Combo(T("Language"), Languages.GetValueOrDefault(Config.Language, T("Automatic"))))
            if (language)
            {
                if (ImGui.Selectable(T("Automatic"), Config.Language == "")) ChangeLanguage("");
                foreach (var (code, name) in Languages)
                    if (ImGui.Selectable(name, Config.Language == code)) ChangeLanguage(code);
            }

        void ChangeLanguage(string code)
        {
            Config.Language = code;
            Select(code);
            Save();
        }
    }

    internal void DrawFolder()
    {
        ImGui.TextWrapped(session.Territory.CacheDirectory);
        ImGui.TextWrapped(T("Choose the same local folder on each client. Existing files stay in place."));
        if (ImGui.Button(T("Choose folder")))
            Dialogs.OpenFolderDialog(T("Mesh folder"), (ok, path) =>
            {
                if (!ok || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(path)) return;
                ChangeFolder(Path.GetFullPath(path));
            }, session.Territory.CacheDirectory, false);
        ImGui.SameLine();
        if (ImGui.Button(T("Use default"))) ChangeFolder("");
        if (!session.MeshFolderIsActive && Config.MeshFolder.Length > 0) ImGui.TextWrapped(Config.MeshFolder);
        if (session.MeshFolderPending) ImGui.TextWrapped(T("The new folder applies once travel and loading finish."));
        if (folderError != null) ImGui.TextWrapped(folderError);

        void ChangeFolder(string folder)
        {
            folderError = null;
            try { session.ChangeMeshFolder(folder); }
            catch (Exception error)
            {
                folderError = error.Message;
                Svc.Log.Warning(error, "Cannot use mesh folder {Folder}", folder);
            }
        }
    }

    internal void DrawShortcuts()
    {
        ImGui.TextWrapped(T("Select an action, then press Ctrl, Shift or Alt with a letter or digit. Escape cancels."));
        if (Config.ShowWorldAndHousingUI)
        {
            ImGui.TextWrapped(T("Add destinations in the address book to assign them shortcuts."));
            if (ImGui.Button(T("Address book"))) ShowPage?.Invoke(Actions[AddressBook]);
            ImGui.SameLine();
        }
        using (ImRaii.Disabled(!Svc.ClientState.IsLoggedIn))
            if (ImGui.Button(T("Open quick search"))) search.Open("");
        using var table = ImRaii.Table("##keys", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchSame);
        if (!table) return;
        foreach (var (id, action) in Actions)
            if (ShortcutEnabled(id)) Row(id, T(action[(action.IndexOf('/') + 1)..]));
        if (Config.ShowWorldAndHousingUI)
            foreach (var (id, address) in Config.Addresses) Row(id, $"{T("Address")} #{id}    {address.Name}");

        void Row(int id, string name)
        {
            using var scope = ImRaii.PushId(id);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(name);
            ImGui.TableNextColumn();
            DrawBinding(id);
        }
    }

    internal void DrawBinding(int id)
    {
        var key = Binding(id);
        if (ImGui.Button(listening == id ? "..." : Caption(key)))
        {
            listening = id;
            conflict = null;
        }
        if (key != 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(T("Clear"))) Bind(id, 0);
        }
        if (listening == id && conflict != null) ImGui.TextWrapped(T(conflict));
    }

    private bool ShortcutEnabled(int id) => Config.ShowWorldAndHousingUI || id < 0 && id != AddressBook;

    private int Binding(int id)
    {
        if (!ShortcutEnabled(id)) return 0;
        var old = NavigationPreferences.Current.Display.SearchKey;
        return Config.Shortcuts.GetValueOrDefault(id, id == Find && old is >= 1 and <= 26 ? 300 + old : 0);
    }

    private static string Caption(int chord)
    {
        var mods = chord / 100;
        int key = chord % 100;
        if (key is < 1 or > 36) return T("Assign");
        return ((mods & 1) != 0 ? "Ctrl+" : "") + ((mods & 2) != 0 ? "Shift+" : "") +
            ((mods & 4) != 0 ? "Alt+" : "") + (char)(key <= 26 ? 'A' + key - 1 : '0' + key - 27);
    }

    private void Bind(int id, int chord)
    {
        listening = null;
        conflict = null;
        if (chord != 0 && Actions.Keys.Concat(Config.Addresses.Keys).Any(k => k != id && Binding(k) == chord))
        {
            listening = id;
            conflict = "Shortcut already assigned.";
            return;
        }
        Config.Shortcuts[id] = chord;
        Save();
    }

    private ulong held;

    private ulong PressedKeys()
    {
        var down = Debug.WorldPicker.IsDown((int)VirtualKey.ESCAPE) ? 1ul : 0;
        for (var i = 1; i <= 36; ++i)
            if (Debug.WorldPicker.IsDown(i <= 26 ? 'A' + i - 1 : '0' + i - 27)) down |= 1ul << i;
        var pressed = down & ~held;
        held = down;
        return pressed;
    }

    internal unsafe void Update(bool editing)
    {
        var pressed = PressedKeys();
        if (!editing || (pressed & 1) != 0) listening = null;
        var io = ImGui.GetIO();
        var mods = (io.KeyCtrl ? 1 : 0) | (io.KeyShift ? 2 : 0) | (io.KeyAlt ? 4 : 0);
        if (mods == 0 || io.WantTextInput || (!editing && !Svc.ClientState.IsLoggedIn)) return;
        var input = UIInputData.Instance();
        if ((input == null || !input->CursorInputs.IsGameWindowFocused) && !Debug.WorldPicker.PluginFocused) return;
        var atk = RaptureAtkModule.Instance();
        if (atk != null && atk->IsTextInputActive()) return;
        for (int i = 1; i <= 36; ++i)
        {
            if ((pressed & 1ul << i) == 0) continue;
            var chord = mods * 100 + i;
            if (listening.HasValue) Bind(listening.Value, chord);
            else
            {
                foreach (var (id, action) in Actions)
                {
                    if (Binding(id) != chord) continue;
                    switch (id)
                    {
                        case Stop: session.Stop(); break;
                        case Find: if (Svc.ClientState.IsLoggedIn) search.Open(""); break;
                        case Toggle: ShowPage?.Invoke(null); break;
                        case Flag: if (CanTravel()) session.Travel.RunTravelCommand("flag"); break;
                        case Pick: if (CanTravel()) PickAndGo?.Invoke(); break;
                        default: ShowPage?.Invoke(action); break;
                    }
                    return;
                }
                if (Config.ShowWorldAndHousingUI && CanTravel())
                    foreach (var id in Config.Addresses.Keys)
                        if (Binding(id) == chord)
                        {
                            session.Travel.TravelToAddress(id);
                            break;
                        }
            }
            return;
        }
    }

    private bool CanTravel() => Svc.Objects.LocalPlayer != null && !session.Travel.IsPathing;
}
