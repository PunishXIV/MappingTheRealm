using MappingTheRealm.WorldTravel;
using System;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation.TravelUI;

internal sealed partial class WorldTravelUI
{
    private MappingNavigator? _navigator;
    private bool _loadingData;
    private bool _dataLoadAttempted;
    private string _dataError = string.Empty;

    private async Task LoadDataAsync()
    {
        _dataLoadAttempted = true;
        _loadingData = true;
        _dataError = string.Empty;
        try
        {
            var navigator = await service.LoadNavigatorAsync();
            await Svc.Framework.Run(() => _navigator = navigator);
        }
        catch (Exception exception)
        {
            await Svc.Framework.Run(() => _dataError = exception.Message);
        }
        finally
        {
            await Svc.Framework.Run(() => _loadingData = false);
        }
    }

    private void EnsureDataLoaded()
    {
        if (!_dataLoadAttempted && !_loadingData && _navigator is null)
            _ = LoadDataAsync();
    }
}
