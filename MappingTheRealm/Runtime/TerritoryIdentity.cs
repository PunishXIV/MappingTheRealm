using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal sealed class TerritoryIdentity
{
    private uint? territory;
    private bool waitForFestival;
    private string background = "";
    private ExdZoneSharedGroup[] requirements = [];
    private uint[] choices = [];
    private readonly LayoutKey formatted = new();

    public unsafe string Read()
    {
        var layout = LayoutWorld.Instance()->ActiveLayout;
        if (layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
        {
            territory = null;
            return "";
        }

        var (id, filterKey) = Resolve(layout);
        if (territory != id)
            ReadSheet(id);

        var festivals = layout->ActiveFestivals;
        if (waitForFestival && festivals[0].Id == 0 && festivals[0].Phase == 0)
            return "";

        for (int i = 0; i < requirements.Length; i++)
            choices[i] = ZoneRequirements.Select(requirements[i]);

        return formatted.Get(background, filterKey,
            Pack(festivals[0]), Pack(festivals[1]), Pack(festivals[2]), Pack(festivals[3]), choices);
    }

    internal static uint Pack(GameMain.Festival festival) => ((uint)festival.Phase << 16) | festival.Id;

    private static unsafe (uint territory, uint filter) Resolve(LayoutManager* layout)
    {
        var filter = LayoutAccess.FindFilter(layout);
        return filter == null ? (layout->TerritoryTypeId, 0u) : (filter->TerritoryTypeId, filter->Key);
    }

    internal static unsafe string CacheKey(SceneDefinition scene)
    {
        var (id, key) = Resolve(LayoutWorld.Instance()->ActiveLayout);
        var row = EnglishData.Row<TerritoryType>(id);
        return SceneInputs.CacheKey(row?.Bg.ToString() ?? "", key, scene.FestivalLayers, scene.ZoneSGs);
    }

    private void ReadSheet(uint id)
    {
        if (EnglishData.Row<TerritoryType>(id) is not { } row)
        {
            territory = null;
            background = "";
            waitForFestival = false;
            requirements = [];
            choices = [];
            return;
        }

        var groups = row.ZoneSharedGroup.Value;
        requirements = new ExdZoneSharedGroup[groups.Count];
        choices = new uint[groups.Count];
        int i = 0;
        foreach (var group in groups)
            requirements[i++] = group;
        waitForFestival = row.TerritoryIntendedUse.RowId == 60;
        background = row.Bg.ToString();
        territory = id;
    }
}
