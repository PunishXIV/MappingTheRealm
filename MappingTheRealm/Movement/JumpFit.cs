using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Geometry;
using MappingTheRealm.Transfers;
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation.Movement;

internal sealed class JumpFit : IDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly CancellationToken token;
    private readonly GroundMeshManager mesh;
    private readonly TransferRefit request;
    private readonly float speed;
    private readonly float[] rates;
    private readonly float requestedRate;
    private readonly float[]? frames;
    private readonly Task<(JumpPlan? Plan, float LandingRate)> result;

    internal JumpFit(GroundMeshManager mesh, TransferRefit request)
    {
        this.mesh = mesh;
        this.request = request;
        speed = GroundMovement.Live.RunSpeed;
        rates = GroundMovement.Live.Rates();
        frames = GroundMovement.Live.Frames.SnapshotForRefit();
        requestedRate = rates[0];
        token = cancellation.Token;
        result = Task.Run(Calculate, token);
    }

    private (JumpPlan?, float) Calculate()
    {
        token.ThrowIfCancellationRequested();
        var margin = new Vector3(3, 4, 3);
        var bounds = new Aabb(Vector3.Min(request.Standing, request.Landing) - margin,
            Vector3.Max(request.Standing, request.Landing) + margin);
        if (mesh.Collision(bounds) is not { } collision) return (null, -1f);
        token.ThrowIfCancellationRequested();
        var generator = new TransferGenerator(collision, GroundTiles.Body, new JumpPhysics { RunSpeed = speed });
        if (frames is null)
            return (generator.FitFrom(request.Standing, request.Takeoff, request.Landing, request.Direction, request.Rest, rates, token), -1f);
        var plan = generator.FitFromSampled(request.Standing, request.Takeoff, request.Landing, request.Direction,
            request.Rest, rates, frames, FrameTimeRing.RefitSamples, out var landingRate,
            TransferGenerator.SampledLandingTolerance, token);
        return (plan, landingRate);
    }

    internal bool TryApply(GroundTransferController controller, out string? message)
    {
        message = null;
        if (!result.IsCompleted) return false;
        var (plan, rate) = result.IsCompletedSuccessfully ? result.Result : (null, -1f);
        message = controller.RefitDone(plan, requestedRate, rate);
        return true;
    }

    public void Dispose()
    {
        if (!result.IsCompleted) cancellation.Cancel();
        cancellation.Dispose();
        if (!result.IsCompletedSuccessfully)
            _ = result.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
