using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Navigation.Debug;

internal static partial class WorldPicker
{
	private const float PickDistance = 1000;
	private static readonly nint GameWindow = Process.GetCurrentProcess().MainWindowHandle;

	internal static bool GameFocused => GameWindow != 0 && GetForegroundWindow() == GameWindow;
	internal static unsafe bool PluginFocused => GameFocused || !ImGui.FindViewportByPlatformHandle((void*)GetForegroundWindow()).IsNull;
	internal static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

	internal static bool TryPoint(ref bool previous, out Vector3 hit, out bool clicked)
	{
		var found = TryDestination(ref previous, false, out var surface, out clicked, ignoreBarriers: false);
		hit = surface.Point;
		return found;
	}

	internal static bool TryDestination(ref bool previous, bool requireFloor, out DestinationSurface hit, out bool clicked, bool ignoreBarriers = true)
	{
		bool down = IsDown(1);
		clicked = down && !previous;
		previous = down;
		hit = default;
		return !ImGui.GetIO().WantCaptureMouse && GetForegroundWindow() == GameWindow &&
			Raycast(ImGui.GetMousePos(), requireFloor, ignoreBarriers, out hit);
	}

	private static unsafe bool Raycast(Vector2 cursor, bool requireFloor, bool ignoreBarriers, out DestinationSurface surface)
	{
		surface = default;
		var cameras = CameraManager.Instance();
		var framework = Framework.Instance();
		if (cameras == null || framework == null)
			return false;
		var camera = cameras->CurrentCamera;
		var module = framework->BGCollisionModule;
		if (camera == null || module == null)
			return false;
		var ray = camera->ScreenPointToRay(cursor - ImGui.GetMainViewport().Pos);
		Vector3 origin = ray.Origin, direction = ray.Direction;
		if (!Cast(origin, direction, PickDistance, out surface))
			return false;
		if (!requireFloor || surface.IsFloor)
			return true;

		var probe = surface.ProbeOrigin(origin);
		var depth = DestinationSurface.ProbeDepth + probe.Y - surface.Point.Y;
		if (!Cast(probe, -Vector3.UnitY, depth, out var floor))
			return false;
		if (!surface.SupportsPick(floor))
			return false;
		surface = floor;
		return true;

		bool Cast(Vector3 start, Vector3 dir, float distance, out DestinationSurface nearest)
		{
			nearest = default;
			var found = false;
			foreach (var (mask, value) in DestinationSurface.PickFilters(ignoreBarriers))
			{
				var filter = new RaycastMaterialFilter { Mask = mask, Value = value };
				var hit = default(RaycastHit);
				if (!module->RaycastMaterialFilter(&hit, &start, &dir, distance, 1, (int*)&filter))
					continue;
				distance = hit.Distance;
				nearest = DestinationSurface.FromHit(hit.Point, hit.Normal, hit.V1, hit.V2, hit.V3, dir);
				found = true;
			}
			return found;
		}
	}

	[LibraryImport("user32.dll")]
	private static partial short GetAsyncKeyState(int key);

	[LibraryImport("user32.dll")]
	private static partial nint GetForegroundWindow();
}
