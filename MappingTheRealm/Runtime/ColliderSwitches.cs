using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using System;
using System.Collections.Generic;

namespace MappingTheRealm.Navigation;

internal sealed unsafe class ColliderSwitches : IDisposable
{
    private delegate void Switch(ILayoutInstance* instance, byte active);

    private readonly List<Hook<Switch>> hooks = [];
    private readonly HashSet<ColliderKey> seen = [];
    private Switch? part, box, collider;
    private bool failed;
    private volatile bool pending;
    private int signals;

    internal bool Pending => pending;
    internal int Signals => signals;

    internal void Attach()
    {
        var world = LayoutWorld.Instance();
        if (failed || part != null && collider != null || world == null || world->ActiveLayout == null) return;
        try
        {
            var instance = part == null ? First(world->ActiveLayout, InstanceType.BgPart) : null;
            if (instance != null)
            {
                part = Replace((nint)(&instance->VirtualTable->SetActive), SetPart);
                hooks[^1].Enable();
            }
            instance = collider == null ? First(world->ActiveLayout, InstanceType.CollisionBox) : null;
            if (instance != null)
            {
                box = Replace((nint)(&instance->VirtualTable->SetActive), SetBox);
                collider = Replace((nint)(&instance->VirtualTable->SetColliderActive), SetCollider);
                hooks[^2].Enable();
                hooks[^1].Enable();
            }
        }
        catch (Exception error)
        {
            failed = true;
            Dispose();
            Svc.Log.Error(error, "Collision switches cannot be watched");
        }
    }

    internal void Read() => pending = false;

    internal int Unsignalled(List<ColliderKey> switched)
    {
        lock (seen)
        {
            var missed = switched.FindAll(key => !seen.Contains(key)).Count;
            Clear();
            return missed;
        }
    }

    internal void Clear()
    {
        lock (seen)
        {
            seen.Clear();
            signals = 0;
        }
    }

    public void Dispose() => hooks.ForEach(static hook => hook.Dispose());

    private static ILayoutInstance* First(LayoutManager* layout, InstanceType type)
    {
        var instances = layout->InstancesByType.FindPtr(type);
        if (instances != null)
            foreach (var (_, entry) in *instances)
                if (entry.Value != null)
                    return entry.Value;
        return null;
    }

    private Switch Replace(nint slot, Switch detour)
    {
        var hook = Svc.Hook.HookFromFunctionPointerVariable(slot, detour);
        hooks.Add(hook);
        return hook.Original;
    }

    private void SetPart(ILayoutInstance* instance, byte active)
    {
        var before = instance->IsActive;
        part!(instance, active);
        var background = (BgPartsLayoutInstance*)instance;
        if (instance->IsActive != before && (background->CollisionMeshPathCrc | background->AnalyticShapeDataCrc) != 0)
            Signal(true, instance);
    }

    private void SetBox(ILayoutInstance* instance, byte active)
    {
        var before = State(instance);
        box!(instance, active);
        if (State(instance) != before) Signal(false, instance);
    }

    private void SetCollider(ILayoutInstance* instance, byte active)
    {
        var before = State(instance);
        collider!(instance, active);
        if (State(instance) != before) Signal(false, instance);
    }

    private static (bool Active, bool Loaded, bool Solid) State(ILayoutInstance* instance) =>
        (instance->IsActive, instance->IsColliderLoaded(), instance->IsColliderActive());

    private void Signal(bool background, ILayoutInstance* instance)
    {
        lock (seen)
        {
            seen.Add(new(background, ((ulong)instance->Id.InstanceKey << 32) | instance->SubId));
            signals++;
        }
        pending = true;
    }
}
