using System;
using System.Text.RegularExpressions;
using Dalamud.Game.Text.Evaluator;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private const string PorterDialogueSheet = "transport/ChocoboTaxiStand";
    private static readonly uint[] PorterHireRows = [18, 22, 98, 179];
    private string porterDestinationEntry = string.Empty;
    private string porterConfirmation = string.Empty;

    private bool PrepareChocoboPorterUi(uint sourceStand, uint destinationStand)
    {
        if (!Svc.Data.GetExcelSheet<ChocoboTaxiStand>().TryGetRow(sourceStand, out var stand))
            return false;

        var taxis = Svc.Data.GetExcelSheet<ChocoboTaxi>();
        foreach (var target in stand.TargetLocations)
        {
            if (target.RowId == 0) continue;
            for (var id = target.RowId; taxis.TryGetRow(id, out var taxi); id++)
            {
                if (!taxi.Location.IsValid) continue;
                if (taxi.Location.RowId != destinationStand) break;

                Span<SeStringParameter> parameters = [destinationStand, (uint)taxi.Fare, (uint)taxi.TimeRequired];
                porterDestinationEntry = Svc.SeStringEvaluator.EvaluateFromAddon(0x18FEF, parameters, Svc.ClientState.ClientLanguage)
                    .ExtractText().NormalizeWhitespaces();
                var dialogue = Svc.Data.GetExcelSheet<RawRow>(name: PorterDialogueSheet);
                porterConfirmation = NormalizePorterPrompt(
                    Svc.SeStringEvaluator.Evaluate(dialogue.GetRow(69).ReadStringColumn(1), parameters, Svc.ClientState.ClientLanguage).ExtractText());
                return porterDestinationEntry.Length != 0 && porterConfirmation.Length != 0;
            }
        }
        return false;
    }

    private unsafe bool SelectChocoboPorterDestination()
    {
        if (!AddonHelper.TryGetAddonByName("SelectString", out AddonSelectString* addon) ||
            !AddonHelper.IsAddonReady(&addon->AtkUnitBase))
            return false;
        if (TrySelectMenuEntry(addon, porterDestinationEntry))
            return true;

        var dialogue = Svc.Data.GetExcelSheet<RawRow>(name: PorterDialogueSheet);
        foreach (var rowId in PorterHireRows)
        {
            var option = dialogue.GetRow(rowId).ReadStringColumn(1).ExtractText().NormalizeWhitespaces();
            if (TrySelectMenuEntry(addon, option)) break;
        }
        return false;
    }

    private unsafe bool TryConfirmChocoboPorter()
    {
        if (AddonHelper.TryGetAddonByName("SelectYesno", out AddonSelectYesno* yesNo) &&
            AddonHelper.IsAddonReady(&yesNo->AtkUnitBase))
        {
            return yesNo->YesButton is not null && yesNo->YesButton->IsEnabled &&
                   (MatchesPorterPrompt(ReadYesNoPrompt(yesNo)) || MatchesPorterPrompt(ReadPorterPromptNode(yesNo->PromptText))) &&
                   yesNo->AtkUnitBase.FireCallbackInt(0);
        }

        if (!AddonHelper.TryGetAddonByName("SelectString", out AddonSelectString* select) ||
            !AddonHelper.IsAddonReady(&select->AtkUnitBase) ||
            !MatchesPorterPrompt(ReadPorterPromptNode(select->GetTextNodeById(2))))
            return false;

        var dialogue = Svc.Data.GetExcelSheet<RawRow>(name: PorterDialogueSheet);
        return TrySelectMenuEntry(select, dialogue.GetRow(70).ReadStringColumn(1).ExtractText().NormalizeWhitespaces());
    }

    private bool MatchesPorterPrompt(string prompt) => porterConfirmation.Length != 0 &&
        NormalizePorterPrompt(prompt).Equals(porterConfirmation, StringComparison.Ordinal);

    private static string NormalizePorterPrompt(string prompt) =>
        Regex.Replace(prompt, @"\s+", " ").Trim();

    private static unsafe string ReadYesNoPrompt(AddonSelectYesno* addon)
    {
        if (addon->AtkValuesCount == 0 || addon->AtkValues is null) return string.Empty;
        var prompt = addon->StandardTypedAtkValues->PromptText;
        return (prompt.Type & AtkValueType.TypeMask) is AtkValueType.String or AtkValueType.ConstString
            ? ReadPorterText((byte*)prompt.String)
            : string.Empty;
    }

    private static unsafe string ReadPorterPromptNode(AtkTextNode* prompt) =>
        prompt is null ? string.Empty : ReadPorterText((byte*)prompt->NodeText.StringPtr);

    private unsafe void LogPorterConfirmation()
    {
        if (!AddonHelper.TryGetAddonByName("SelectYesno", out AddonSelectYesno* addon) || !addon->IsVisible)
            return;
        Svc.Log.Debug("Porter confirmation expected {Expected}; addon text {Actual}; rendered text {Rendered}; yes enabled {Enabled}",
            porterConfirmation, ReadYesNoPrompt(addon), ReadPorterPromptNode(addon->PromptText),
            addon->YesButton is not null && addon->YesButton->IsEnabled);
    }

    internal static unsafe bool TrySelectMenuEntry(AddonSelectString* addon, string expected, StringComparison comparison = StringComparison.Ordinal)
    {
        if (expected.Length == 0 || addon->PopupMenu.EntryNames is null) return false;
        for (var i = 0; i < addon->PopupMenu.EntryCount; i++)
        {
            if (!ReadPorterText((byte*)addon->PopupMenu.EntryNames[i]).Equals(expected, comparison))
                continue;
            AddonHelper.Select(&addon->AtkUnitBase, i);
            return true;
        }
        return false;
    }

    private static unsafe string ReadPorterText(byte* text) => text is null
        ? string.Empty : new ReadOnlySeStringSpan(text).ExtractText().NormalizeWhitespaces();
}
