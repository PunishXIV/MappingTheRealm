using System;
using System.Reflection;

namespace MappingTheRealm.Navigation;

internal static class LegacyBridge
{
    internal static bool NeedsDropPlan(bool fly, int count, float fromY, float toY) =>
        !fly && count == 1 && fromY - toY >= Movement.RouteCursor.HeavyDropHeight;

    internal static bool Reserved(object exposed, bool loaded, bool boot)
    {
        if (loaded) return true;
        try
        {
            foreach (var field in exposed.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
                if (field.FieldType.GetProperty("IsWantedByAnyProfile") is { } wanted &&
                    wanted.GetValue(field.GetValue(exposed)) is bool enabled)
                    return enabled;
        }
        catch (TargetInvocationException) { }
        return boot;
    }

    internal static Action Publish<T>(T gate, Action<ShutdownPlan, T> bind) where T : class
    {
        var channel = gate.GetType().GetProperty("Channel", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(gate)
            ?? throw new InvalidOperationException("Cannot verify legacy IPC ownership.");
        var func = channel.GetType().GetProperty("Func");
        var action = channel.GetType().GetProperty("Action");
        if (func == null || action == null)
            throw new InvalidOperationException("Cannot verify legacy IPC handlers.");

        var lifetime = new ShutdownPlan();
        try
        {
            bind(lifetime, gate);
            var slot = func.GetValue(channel) != null ? func : action;
            var handler = slot.GetValue(channel);
            return () =>
            {
                if (ReferenceEquals(handler, slot.GetValue(channel))) lifetime.Dispose();
            };
        }
        catch (Exception error)
        {
            lifetime.Rollback(error);
            throw;
        }
    }
}
