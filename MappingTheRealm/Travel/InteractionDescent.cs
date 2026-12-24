using System.Runtime.InteropServices;

namespace MappingTheRealm;

internal sealed unsafe class InteractionDescent
{
    internal enum StartResult { Started, AlreadyDescending, BindingsUnavailable, ControllerBusy, Rejected }

    private const string ExecuteSignature = "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 56 41 57 48 83 EC 20 44 0F B6 7A 08";
    private const string EndSignature = "48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 20 48 8B D9 48 8B FA 0F B6 89 85 05 00 00";
    private const string ControllerSignature = "84 DB 74 28 48 8D 15 ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? EB 13";
    private const int ControlModeOffset = 0x585;
    private const byte StopMode = 1;
    private const byte DescendMode = 5;

    [StructLayout(LayoutKind.Explicit, Size = 0x10)]
    private struct MoveCommand
    {
        [FieldOffset(8)] public byte Type;
    }

    private nint controller;
    private delegate* unmanaged<nint, MoveCommand*, void> execute;
    private delegate* unmanaged<nint, MoveCommand*, void> end;
    private bool resolved;
    private bool ownsDescent;

    internal byte? ControllerMode => controller == 0 ? null : *(byte*)(controller + ControlModeOffset);

    public StartResult TryStart(out byte? previousMode)
    {
        if (!resolved)
        {
            resolved = true;
            if (Svc.SigScanner.TryScanText(ExecuteSignature, out var executeAddress) &&
                Svc.SigScanner.TryScanText(EndSignature, out var endAddress) &&
                Svc.SigScanner.TryScanText(ControllerSignature, out var callSite))
            {
                if (callSite + 23 + *(int*)(callSite + 19) == executeAddress)
                {
                    controller = callSite + 18 + *(int*)(callSite + 14);
                    execute = (delegate* unmanaged<nint, MoveCommand*, void>)executeAddress;
                    end = (delegate* unmanaged<nint, MoveCommand*, void>)endAddress;
                }
            }
        }

        previousMode = ControllerMode;
        if (previousMode is not { } mode)
            return StartResult.BindingsUnavailable;
        if (mode == DescendMode)
            return StartResult.AlreadyDescending;
        if (mode is not (0 or StopMode))
            return StartResult.ControllerBusy;

        var command = new MoveCommand { Type = DescendMode };
        execute(controller, &command);
        ownsDescent = *(byte*)(controller + ControlModeOffset) == DescendMode;
        return ownsDescent ? StartResult.Started : StartResult.Rejected;
    }

    public void Stop()
    {
        if (!ownsDescent)
            return;
        if (!Svc.Framework.IsInFrameworkUpdateThread)
        {
            _ = Svc.Framework.RunOnFrameworkThread(Stop);
            return;
        }

        ownsDescent = false;
        if (*(byte*)(controller + ControlModeOffset) != DescendMode)
            return;

        var command = new MoveCommand { Type = DescendMode };
        end(controller, &command);
    }
}
