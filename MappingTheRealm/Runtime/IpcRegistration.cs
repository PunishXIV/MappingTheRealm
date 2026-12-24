using Dalamud.Plugin.Ipc;
using System;

namespace MappingTheRealm;

internal static class IpcRegistration
{
    internal static void PublishFunc<TResult>(this ShutdownPlan lifetime,
        ICallGateProvider<TResult> gate, Func<TResult> handler)
    {
        gate.RegisterFunc(handler);
        lifetime.Append(gate.UnregisterFunc);
    }

    internal static void PublishFunc<T1, TResult>(this ShutdownPlan lifetime,
        ICallGateProvider<T1, TResult> gate, Func<T1, TResult> handler)
    {
        gate.RegisterFunc(handler);
        lifetime.Append(gate.UnregisterFunc);
    }

    internal static void PublishFunc<T1, T2, TResult>(this ShutdownPlan lifetime,
        ICallGateProvider<T1, T2, TResult> gate, Func<T1, T2, TResult> handler)
    {
        gate.RegisterFunc(handler);
        lifetime.Append(gate.UnregisterFunc);
    }

    internal static void PublishFunc<T1, T2, T3, TResult>(this ShutdownPlan lifetime,
        ICallGateProvider<T1, T2, T3, TResult> gate, Func<T1, T2, T3, TResult> handler)
    {
        gate.RegisterFunc(handler);
        lifetime.Append(gate.UnregisterFunc);
    }

    internal static void PublishFunc<T1, T2, T3, T4, TResult>(this ShutdownPlan lifetime,
        ICallGateProvider<T1, T2, T3, T4, TResult> gate, Func<T1, T2, T3, T4, TResult> handler)
    {
        gate.RegisterFunc(handler);
        lifetime.Append(gate.UnregisterFunc);
    }

    internal static void PublishFunc<T1, T2, T3, T4, T5, TResult>(this ShutdownPlan lifetime,
        ICallGateProvider<T1, T2, T3, T4, T5, TResult> gate, Func<T1, T2, T3, T4, T5, TResult> handler)
    {
        gate.RegisterFunc(handler);
        lifetime.Append(gate.UnregisterFunc);
    }

    internal static void PublishAction(this ShutdownPlan lifetime,
        ICallGateProvider<object> gate, Action handler)
    {
        gate.RegisterAction(handler);
        lifetime.Append(gate.UnregisterAction);
    }
}
