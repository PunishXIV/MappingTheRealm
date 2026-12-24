using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal static class StartupCompilation
{
    internal static void Schedule(bool opensOverview)
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled) return;
        _ = Task.Run(() =>
        {
            try
            {
                if (opensOverview)
                {
                    Prepare(typeof(WorldTravelUI), nameof(WorldTravelUI.DrawRoute), nameof(WorldTravelUI.DrawDestinationRows),
                        "DrawDestinationSelector", "Destinations");
                    Prepare(typeof(MainWindow), "Header", "PageStrip");
                }

                Prepare(typeof(GroundMeshManager), nameof(GroundMeshManager.Update), "UpdatePrebuild", "PrepareScene");
                Prepare(typeof(SceneDefinition), nameof(SceneDefinition.FillFromActiveLayout), nameof(SceneDefinition.RemoveRuntimeFurnishings));
                Prepare(typeof(LayoutCapture), nameof(LayoutCapture.Append), "Capture", "Background", "RememberPath");
                Prepare(typeof(ZoneRequirements), nameof(ZoneRequirements.Active));
                Prepare(typeof(LayoutAccess), nameof(LayoutAccess.FindFilter));
                Prepare(typeof(LayoutKey), nameof(LayoutKey.Get));
                Prepare(typeof(SceneInputs), nameof(SceneInputs.CacheKey), "AppendHex");
                Prepare(typeof(TerritoryIdentity), nameof(TerritoryIdentity.Read), "ReadSheet", nameof(TerritoryIdentity.CacheKey));
                Prepare(typeof(TerritoryNavigation), nameof(TerritoryNavigation.Reload), "LoadAsync", "WaitForLayoutAsync",
                    "CaptureScene", nameof(TerritoryNavigation.HousingWardSuffix),
                    nameof(TerritoryNavigation.HousingWardPending), "CheckColliderChanges");
                Prepare(typeof(TerritoryWorkQueue), nameof(TerritoryWorkQueue.Post), "ObserveAsync");
                Prepare(typeof(GroundMovement), nameof(GroundMovement.Observe));
                Prepare(typeof(RouteFollower), nameof(RouteFollower.Update), "Resume", "Release");
                Prepare(typeof(ClientControls), nameof(ClientControls.Release));

                Prepare(typeof(ColliderSurvey), nameof(ColliderSurvey.Poll), nameof(ColliderSurvey.Capture),
                    nameof(ColliderSurvey.SameFurnishing));
                Prepare(typeof(ColliderState), nameof(ColliderState.SameStatic), nameof(ColliderState.Same));
                Prepare(typeof(TerritoryNavigation), "MarkKnownFurnishing", "QueueColliderRebuild");
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine(error);
            }
        });
    }

    private static void Prepare(Type type, params ReadOnlySpan<string> names)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (var name in names)
        {
            if (type.GetMethod(name, flags) is not { } method)
                continue;
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
            if (method.GetCustomAttribute<AsyncStateMachineAttribute>() is { } state &&
                state.StateMachineType.GetMethod(nameof(IAsyncStateMachine.MoveNext), flags) is { } body)
                RuntimeHelpers.PrepareMethod(body.MethodHandle);
        }
    }
}
