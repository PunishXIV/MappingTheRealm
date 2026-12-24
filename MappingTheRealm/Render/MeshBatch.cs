using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using SharpDX.Direct3D11;
using Format = SharpDX.DXGI.Format;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace MappingTheRealm.Navigation.Render;

public record struct MeshRange(int FirstVertex, int FirstPrimitive, int NumPrimitives, int FirstInstance, int NumInstances);

[StructLayout(LayoutKind.Sequential)]
public readonly record struct MeshTransform(Vector4 X, Vector4 Y, Vector4 Z, Vector4 Color)
{
    public MeshTransform(Matrix4x3 world, Vector4 color) : this(
        new(world.M11, world.M21, world.M31, world.M41),
        new(world.M12, world.M22, world.M32, world.M42),
        new(world.M13, world.M23, world.M33, world.M43), color) { }
}

internal unsafe sealed class MeshStream<T> : IDisposable where T : unmanaged
{
    internal Buffer Buffer { get; }
    internal int Count { get; private set; }
    internal VertexBufferBinding Binding => new(Buffer, sizeof(T), 0);
    private readonly int capacity;
    private readonly DeviceContext context;
    private T* address;

    internal MeshStream(RenderContext render, int size, BindFlags usage)
    {
        context = render.Context;
        capacity = Math.Max(1, size);
        Buffer = new(render.Device, new BufferDescription
        {
            SizeInBytes = checked(capacity * sizeof(T)),
            BindFlags = usage,
            Usage = ResourceUsage.Dynamic,
            CpuAccessFlags = CpuAccessFlags.Write
        });
    }

    internal void Begin()
    {
        address = (T*)context.MapSubresource(Buffer, 0, MapMode.WriteDiscard, MapFlags.None).DataPointer;
        Count = 0;
    }

    internal void Write(T item)
    {
        if (Count >= capacity)
            throw new ArgumentOutOfRangeException("Buffer overflow");
        if (address == null)
            throw new InvalidOperationException("Mesh stream is not mapped.");
        address[Count++] = item;
    }

    internal void End()
    {
        if (address == null)
            return;
        address = null;
        context.UnmapSubresource(Buffer, 0);
    }

    public void Dispose()
    {
        End();
        Buffer.Dispose();
    }
}

public sealed class MeshBatch : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Face(int A, int B, int C);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Segment(int A, int B);

    private readonly MeshStream<Vector3> vertices;
    private readonly MeshStream<Face> faces;
    private readonly MeshStream<MeshTransform> transforms;
    private readonly MeshStream<Segment>? lines;
    private readonly VertexBufferBinding[] bindings;
    private readonly List<MeshRange> ranges = [];
    private bool writing, disposed;

    public IReadOnlyList<MeshRange> Meshes => ranges;

    public MeshBatch(RenderContext render, int vertexCount, int faceCount, int instanceCount, int lineCount = 0)
    {
        vertices = new(render, vertexCount, BindFlags.VertexBuffer);
        try
        {
            faces = new(render, faceCount, BindFlags.IndexBuffer);
            transforms = new(render, instanceCount, BindFlags.VertexBuffer);
            if (lineCount > 0)
                lines = new(render, lineCount, BindFlags.IndexBuffer);
            bindings = [vertices.Binding, transforms.Binding];
        }
        catch
        {
            lines?.Dispose();
            transforms?.Dispose();
            faces?.Dispose();
            vertices.Dispose();
            throw;
        }
    }

    public Writer Map()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (writing)
            throw new InvalidOperationException("A mesh upload is already in progress.");
        writing = true;
        try
        {
            vertices.Begin();
            faces.Begin();
            transforms.Begin();
            lines?.Begin();
            ranges.Clear();
            return new Writer(this);
        }
        catch
        {
            Finish();
            throw;
        }
    }

    private void Finish()
    {
        writing = false;
        vertices.End();
        faces.End();
        transforms.End();
        lines?.End();
    }

    public sealed class Writer : IDisposable
    {
        private MeshBatch? target;
        internal Writer(MeshBatch batch) => target = batch;
        private MeshBatch Batch => target ?? throw new ObjectDisposedException(nameof(Writer));
        public int NumVertices => Batch.vertices.Count;
        public int NumPrimitives => Batch.faces.Count;
        public int NumInstances => Batch.transforms.Count;
        public int NumLines => Batch.lines?.Count ?? 0;
        public void AddVertex(Vector3 point) => Batch.vertices.Write(point);
        public void AddTriangle(int a, int b, int c) => Batch.faces.Write(new(a, b, c));
        public void AddInstance(MeshTransform transform) => Batch.transforms.Write(transform);
        public void AddLine(int a, int b) => Batch.lines!.Write(new(a, b));
        public void AddMesh(int vertex, int face, int faces, int instance, int instances)
            => Batch.ranges.Add(new(vertex, face, faces, instance, instances));

        public void Dispose()
        {
            var owner = target;
            target = null;
            owner?.Finish();
        }
    }

    public void Bind(RenderContext render) => Bind(render, faces.Buffer);

    private void Bind(RenderContext render, Buffer indices)
    {
        var input = render.Context.InputAssembler;
        input.SetVertexBuffers(0, bindings);
        input.SetIndexBuffer(indices, Format.R32_UInt, 0);
    }

    public void DrawLines(RenderContext render, int firstLine, int numLines, int instance, int numInstances = 1)
    {
        if (lines == null || numLines <= 0)
            return;
        Bind(render, lines.Buffer);
        render.Context.DrawIndexedInstanced(2 * numLines, numInstances, 2 * firstLine, 0, instance);
    }

    public void DrawManual(RenderContext render, MeshRange range)
        => render.Context.DrawIndexedInstanced(3 * range.NumPrimitives, range.NumInstances,
            3 * range.FirstPrimitive, range.FirstVertex, range.FirstInstance);

    public void DrawSubset(RenderContext render, int start, int count)
    {
        Bind(render);
        int first = Math.Clamp(start, 0, ranges.Count);
        int end = first + Math.Clamp(count, 0, ranges.Count - first);
        for (int i = first; i < end; i++)
            DrawManual(render, ranges[i]);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        lines?.Dispose();
        transforms.Dispose();
        faces.Dispose();
        vertices.Dispose();
    }
}
