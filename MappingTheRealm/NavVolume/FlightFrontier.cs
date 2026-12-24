using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Node = MappingTheRealm.Navigation.NavVolume.VoxelPathfind.Node;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed class FlightFrontier
{
    private readonly List<Node> _visited = [];
    private ulong[] _keys = [];
    private int[] _next = [];
    private int[] _heads = [];
    private int _shift = 64;
    private int[] _heap = [];
    private int _count;

    public Span<Node> Nodes => CollectionsMarshal.AsSpan(_visited);
    internal int NodeCapacity => _visited.Capacity;
    public int Best { get; private set; }
    public bool CanExpand => _count != 0 && !(Nodes[Best].HScore <= 0);

    public void Reset()
    {
        Best = _count = 0;
        if (_keys.Length > 131_072)
        {
            _visited.Clear();
            _visited.Capacity = 0;
            _keys = [];
            _next = _heads = _heap = [];
            _shift = 64;
            return;
        }
        if (_visited.Count < _heads.Length / 64)
        {
            for (int i = 0; i < _visited.Count; ++i)
                _heads[Bucket(_keys[i])] = 0;
        }
        else
            Array.Clear(_heads);
        _visited.Clear();
    }

    private int Bucket(ulong voxel) => (int)(unchecked(voxel * 0x9E3779B97F4A7C15UL) >> _shift);

    public int Find(ulong voxel)
    {
        if (_heads.Length == 0) return -1;
        for (int index = _heads[Bucket(voxel)] - 1; index >= 0; index = _next[index])
            if (_keys[index] == voxel) return index;
        return -1;
    }

    private void Link(int id, ulong voxel)
    {
        ref int head = ref _heads[Bucket(voxel)];
        _next[id] = head - 1;
        head = id + 1;
    }

    private void Grow()
    {
        int size = _keys.Length == 0 ? 16 : checked(_keys.Length * 2);
        Array.Resize(ref _keys, size);
        _heads = new int[size];
        _next = new int[size];
        _shift = 64 - System.Numerics.BitOperations.Log2((uint)size);
        for (int i = 0; i < _visited.Count; ++i)
            Link(i, _keys[i]);
    }

    public int Discover(ulong voxel, int parent)
    {
        if (Find(voxel) >= 0)
            throw new ArgumentException("Voxel already discovered.", nameof(voxel));
        return DiscoverNew(voxel, parent);
    }

    internal int DiscoverNew(ulong voxel, int parent)
    {
        System.Diagnostics.Debug.Assert(Find(voxel) < 0);
        int id = _visited.Count;
        if (id == _keys.Length) Grow();
        _keys[id] = voxel;
        Link(id, voxel);
        _visited.Add(new Node
        {
            Voxel = voxel,
            ParentIndex = parent,
            GScore = float.MaxValue,
            HScore = float.MaxValue,
            OpenHeapIndex = -1
        });
        return id;
    }

    public void Schedule(int id)
    {
        var nodes = Nodes;
        ref var entry = ref nodes[id];
        int slot = entry.OpenHeapIndex;
        if (slot < 0)
        {
            if (_count == _heap.Length)
                Array.Resize(ref _heap, Math.Max(16, 2 * _count));
            slot = _count++;
        }

        while (slot > 0)
        {
            int parent = (slot - 1) / 2;
            int other = _heap[parent];
            if (!Earlier(in entry, in nodes[other]))
                break;
            Place(nodes, slot, other);
            slot = parent;
        }
        Place(nodes, slot, id);
        if (entry.HScore < nodes[Best].HScore)
            Best = id;
    }

    public int Take()
    {
        var nodes = Nodes;
        int next = _heap[0];
        nodes[next].OpenHeapIndex = -1;
        if (--_count == 0)
            return next;

        int tail = _heap[_count];
        int slot = 0;
        while (slot < _count / 2)
        {
            int child = slot * 2 + 1;
            if (child + 1 < _count && !Earlier(in nodes[_heap[child]], in nodes[_heap[child + 1]]))
                child++;
            int candidate = _heap[child];
            if (!Earlier(in nodes[candidate], in nodes[tail]))
                break;
            Place(nodes, slot, candidate);
            slot = child;
        }
        Place(nodes, slot, tail);
        return next;
    }

    private void Place(Span<Node> nodes, int slot, int id)
    {
        _heap[slot] = id;
        nodes[id].OpenHeapIndex = slot;
    }

    private static bool Earlier(in Node a, in Node b)
    {
        const float tolerance = 0.00001f;
        float first = a.GScore + a.HScore;
        float second = b.GScore + b.HScore;
        return first + tolerance < second || (!(second + tolerance < first) && a.GScore > b.GScore);
    }
}
