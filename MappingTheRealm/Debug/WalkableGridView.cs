using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Ipc;
using MappingTheRealm.Ground;
using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using WalkableGrid = (System.Numerics.Vector2 Origin, int Size, float[] Heights);

namespace MappingTheRealm.Navigation.Debug;

internal sealed class WalkableGridView : IDisposable
{
    private const int MaxCells = 1024, MaxPointsAcross = 120, Runs = 20;
    private const float HeightRange = 10;
    private static readonly (float Radius, float Cell)[] Cases = [(15, 0.5f), (30, 0.5f), (30, 0.25f), (60, 0.5f), (100, 0.5f), (256, 0.5f), (1024, 2)];

    private sealed record Sample(WalkableGrid? Grid, Vector3 Center, float Radius, float Cell, float Rotation, double CallMs, double TotalMs)
    {
        internal byte[] Pixels = [];
        internal int Filled;
        internal float Lowest = float.MaxValue, Highest = float.MinValue;
    }

    private readonly WorldOverlay overlay;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ICallGateSubscriber<Vector3, float, float, float, CancellationToken, Task<WalkableGrid?>> request;
    private readonly ICallGateSubscriber<uint, Vector2, Vector2, object> groundChanged;
    private readonly List<Sample> measured = [];
    private Task<Sample>? pending;
    private Sample? shown;
    private IDalamudTextureWrap? texture;
    private float radius = 30, cell = 0.5f, rotation;
    private bool follow = true, drawWorld = true, stale = true, benchmarking;
    private string? error;
    private int changes;
    private string lastChange = L.T("None since the plugin loaded");

    internal WalkableGridView(WorldOverlay overlay)
    {
        this.overlay = overlay;
        request = Svc.PluginInterface.GetIpcSubscriber<Vector3, float, float, float, CancellationToken, Task<WalkableGrid?>>("MappingTheRealm.GetWalkableGrid");
        groundChanged = Svc.PluginInterface.GetIpcSubscriber<uint, Vector2, Vector2, object>("MappingTheRealm.GroundChanged");
        groundChanged.Subscribe(OnGroundChanged);
    }

    public void Dispose()
    {
        groundChanged.Unsubscribe(OnGroundChanged);
        lifetime.Cancel();
        texture?.Dispose();
        texture = null;
    }

    private void OnGroundChanged(uint territory, Vector2 min, Vector2 max)
    {
        stale = true;
        changes++;
        lastChange = $"{DateTime.Now:T}    T{territory}    X {min.X:F0} to {max.X:F0}    Z {min.Y:F0} to {max.Y:F0}";
    }

    internal void Draw()
    {
        if (Svc.Objects.LocalPlayer is not { } player) return;
        var position = player.Position;
        Collect();

        ImGui.TextWrapped(L.T("Calls MappingTheRealm.GetWalkableGrid like another plugin would. Sampling runs in the background."));
        using (ImRaii.Disabled(benchmarking))
        {
            ImGui.SetNextItemWidth(220);
            stale |= ImGui.SliderFloat(L.T("Radius (m)"), ref radius, 5, 1024, "%.0f", ImGuiSliderFlags.AlwaysClamp | ImGuiSliderFlags.Logarithmic);
            ImGui.SetNextItemWidth(220);
            stale |= ImGui.SliderFloat(L.T("Cell size (m)"), ref cell, 0.25f, 2, "%.2f", ImGuiSliderFlags.AlwaysClamp);
            cell = MathF.Max(cell, 2 * radius / MaxCells);
            ImGui.SetNextItemWidth(220);
            stale |= ImGui.SliderAngle(L.T("Rotation"), ref rotation, -180, 180);
            UiWidgets.SwitchLabel(L.T("Refresh while moving and after ground changes"), ref follow);
            UiWidgets.SwitchLabel(L.T("Draw in the world"), ref drawWorld);
            var refresh = ImGui.Button(L.T("Refresh"));
            ImGui.SameLine();
            if (ImGui.Button(L.T("Run benchmark")))
            {
                measured.Clear();
                benchmarking = true;
            }
            var moved = shown == null || Vector3.Distance(shown.Center, position) > radius / 4;
            if (!benchmarking && pending == null && (refresh || follow && (stale || moved && error == null)))
            {
                stale = false;
                pending = MeasureAsync(position, radius, cell, rotation, true);
            }
        }
        if (benchmarking)
        {
            ImGui.SameLine();
            if (ImGui.Button(L.T("Cancel"))) benchmarking = false;
            UiWidgets.Progress(measured.Count / (float)(Cases.Length * (Runs + 1)), $"{measured.Count} / {Cases.Length * (Runs + 1)}");
            if (benchmarking && pending == null)
            {
                var next = Cases[measured.Count / (Runs + 1)];
                pending = MeasureAsync(position, next.Radius, next.Cell, 0, false);
            }
        }

        ImGui.TextDisabled(L.F($"GroundChanged    {changes} received    {lastChange}"));
        if (error != null) ImGui.TextWrapped(error);
        DrawBenchmark();
        if (shown is { Grid: { } grid } sample) DrawSample(sample, grid, position);
    }

    private void Collect()
    {
        if (pending is not { IsCompleted: true } done) return;
        pending = null;
        if (!done.IsCompletedSuccessfully)
        {
            error = L.Message(done.Exception?.GetBaseException().Message) ?? L.T("Cancelled");
            benchmarking = false;
            return;
        }
        var sample = done.Result;
        error = sample.Grid == null ? L.T("No walking mesh is ready for this zone. GroundChanged reports when it is.") : null;
        if (sample.Pixels.Length == 0)
        {
            if (sample.Grid == null) { shown = null; benchmarking = false; }
            else if (benchmarking)
            {
                measured.Add(sample with { Grid = null });
                benchmarking = measured.Count < Cases.Length * (Runs + 1);
            }
            return;
        }
        shown = sample;
        var size = sample.Grid!.Value.Size;
        texture?.Dispose();
        texture = Svc.Texture.CreateFromRaw(RawImageSpecification.Rgba32(size, size), sample.Pixels, "MappingTheRealm walkable grid");
    }

    private async Task<Sample> MeasureAsync(Vector3 center, float radius, float cell, float rotation, bool image)
    {
        var start = Stopwatch.GetTimestamp();
        var work = request.InvokeFunc(center, radius, cell, rotation, lifetime.Token);
        var call = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var grid = await work.ConfigureAwait(false);
        var sample = new Sample(grid, center, radius, cell, rotation, call, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        if (!image || grid is not { } result) return sample;
        var pixels = new byte[result.Heights.Length * 4];
        for (var i = 0; i < result.Heights.Length; i++)
        {
            var height = result.Heights[i];
            if (float.IsNaN(height)) continue;
            sample.Filled++;
            sample.Lowest = MathF.Min(sample.Lowest, height);
            sample.Highest = MathF.Max(sample.Highest, height);
            BitConverter.TryWriteBytes(pixels.AsSpan(i * 4), Color(height - center.Y));
        }
        sample.Pixels = pixels;
        return sample;
    }

    private static uint Color(float offset)
    {
        var t = Math.Clamp(offset / HeightRange, -1, 1);
        var level = new Vector4(0.25f, 0.85f, 0.35f, 1);
        return ImGui.ColorConvertFloat4ToU32(Vector4.Lerp(level, t < 0 ? new(0.2f, 0.35f, 1, 1) : new(1, 0.3f, 0.2f, 1), MathF.Abs(t)));
    }

    private void DrawSample(Sample sample, WalkableGrid grid, Vector3 position)
    {
        ImGui.TextUnformatted(L.F($"{grid.Size} x {grid.Size} cells    {grid.Heights.Length * sizeof(float) / 1024:N0} KiB    {sample.TotalMs:F2} ms total    {sample.CallMs:F3} ms on the game thread"));
        ImGui.TextUnformatted(sample.Filled == 0 ? L.T("No walkable cells") :
            L.F($"{100f * sample.Filled / grid.Heights.Length:F0}% walkable    Height {sample.Lowest:F1} to {sample.Highest:F1}"));
        ImGui.TextDisabled((sample.Rotation == 0 ? L.T("North is up.") : L.T("Up is the grid's own north.")) + " " + L.F($"Green is level with the sample center, blue is {HeightRange:F0} m or more below, red is {HeightRange:F0} m or more above."));
        var frame = new PointLocator.SampleFrame(grid.Origin, sample.Rotation);
        if (texture != null)
        {
            var side = MathF.Max(120, MathF.Min(ImGui.GetContentRegionAvail().X, 480));
            var start = ImGui.GetCursorScreenPos();
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(start, start + new Vector2(side), 0xff181818);
            ImGui.Image(texture.Handle, new Vector2(side));
            var (column, row) = frame.Local(position.X, position.Z);
            var at = new Vector2((float)column, (float)row) / sample.Cell;
            if (ImGui.IsItemHovered())
            {
                var hovered = (ImGui.GetMousePos() - start) / side * grid.Size;
                var x = Math.Clamp((int)hovered.X, 0, grid.Size - 1);
                var z = Math.Clamp((int)hovered.Y, 0, grid.Size - 1);
                var height = grid.Heights[z * grid.Size + x];
                var point = frame.World((x + 0.5f) * sample.Cell, (z + 0.5f) * sample.Cell);
                ImGui.SetTooltip($"Heights[{z} * {grid.Size} + {x}]\n{(float.IsNaN(height) ? "NaN" : $"{height:F2}")}\nX {point.X:F2}    Z {point.Y:F2}");
            }
            if (at.X >= 0 && at.Y >= 0 && at.X < grid.Size && at.Y < grid.Size)
                draw.AddCircleFilled(start + at / grid.Size * side, 4, 0xffffffff);
        }
        if (!drawWorld) return;
        var step = (grid.Size + MaxPointsAcross - 1) / MaxPointsAcross;
        for (var z = 0; z < grid.Size; z += step)
            for (var x = 0; x < grid.Size; x += step)
            {
                var height = grid.Heights[z * grid.Size + x];
                if (float.IsNaN(height)) continue;
                var point = frame.World((x + 0.5f) * sample.Cell, (z + 0.5f) * sample.Cell);
                overlay.DrawWorldPointFilled(new(point.X, height + 0.04f, point.Y), 2, Color(height - sample.Center.Y));
            }
    }

    private void DrawBenchmark()
    {
        if (benchmarking || measured.Count == 0) return;
        ImGui.TextDisabled(L.F($"Milliseconds over {Runs} runs after one warm-up. Game thread is the part that blocks the caller."));
        using var table = ImRaii.Table("gridBenchmark", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.SizingFixedFit);
        if (!table) return;
        foreach (var label in new[] { "Radius", "Cell", "KiB", "Median", "Worst", "Game thread (worst)" })
            ImGui.TableSetupColumn(L.T(label));
        ImGui.TableHeadersRow();
        for (var first = 0; first + Runs < measured.Count; first += Runs + 1)
        {
            var runs = measured.GetRange(first + 1, Runs);
            runs.Sort(static (a, b) => a.TotalMs.CompareTo(b.TotalMs));
            var size = 2 * (int)MathF.Ceiling(runs[0].Radius / runs[0].Cell);
            var call = 0.0;
            foreach (var run in runs) call = Math.Max(call, run.CallMs);
            ImGui.TableNextRow();
            Cell($"{runs[0].Radius:F0} m");
            Cell($"{runs[0].Cell:F2} m");
            Cell($"{size * size * sizeof(float) / 1024:N0}");
            Cell($"{(runs[Runs / 2 - 1].TotalMs + runs[Runs / 2].TotalMs) / 2:F2}");
            Cell($"{runs[^1].TotalMs:F2}");
            Cell($"{call:F3}");
        }
        static void Cell(string value) { ImGui.TableNextColumn(); ImGui.TextUnformatted(value); }
    }
}
