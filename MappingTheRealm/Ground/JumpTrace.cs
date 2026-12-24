using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation.Terrain;

public sealed class JumpTrace(string folder)
{
    private StringBuilder? _lines;
    private string _name = "";
    private float _afterPress = -1;
    private float _afterEvent = -1;
    private bool _preparingNext;
    private float _manualLeft;

    public bool ManualActive => _manualLeft > 0;

    public string StartManual(uint territory, float seconds)
    {
        End();
        _name = $"{territory}-manual-{DateTime.Now:yyyyMMdd-HHmmss}.csv";
        _lines = new StringBuilder().AppendLine("frame,dt,x,y,z,event").AppendLine("# manual");
        _manualLeft = seconds;
        return _name;
    }

    public void Transfer(uint territory, GroundTransfer transfer, Vector3 takeoff)
    {
        if (_lines == null)
        {
            _name = $"{territory}-{DateTime.Now:yyyyMMdd-HHmmss}.csv";
            _lines = new StringBuilder().AppendLine("frame,dt,x,y,z,event");
        }
        else if (_afterPress >= 0)
            _preparingNext = true;
        var plan = transfer.Plan;
        _lines.AppendLine(CultureInfo.InvariantCulture,
            $"# stored {transfer.Kind}, plan {plan.Kind} from {plan.Rest:F3} m (replay error {plan.LandingError:F2} m)");
        _lines.AppendLine(CultureInfo.InvariantCulture,
            $"# takeoff {takeoff.X:F4} {takeoff.Y:F4} {takeoff.Z:F4} landing {transfer.Landing.X:F4} {transfer.Landing.Y:F4} {transfer.Landing.Z:F4} direction {plan.Direction.X:F5} {plan.Direction.Y:F5}");
    }

    public void Refit(string refitEvent) => _lines?.Append("# ").AppendLine(refitEvent);

    public void Frame(long frame, float dt, Vector3 position, string? eventName, bool pressed)
    {
        if (_lines == null)
            return;
        _lines.AppendLine(CultureInfo.InvariantCulture,
            $"{frame},{dt:F4},{position.X:F4},{position.Y:F4},{position.Z:F4},{eventName}");
        if (ManualActive)
        {
            _manualLeft -= dt;
            if (_manualLeft <= 0)
                End();
            return;
        }
        if (pressed || eventName == "refused")
        {
            _afterPress = 0;
            _afterEvent = -1;
            _preparingNext = false;
        }
        else if (_afterPress >= 0)
        {
            _afterPress += dt;
            if (eventName != null && _afterEvent < 0)
                _afterEvent = _afterPress;
            if (!_preparingNext && (_afterPress >= 10 || _afterEvent >= 0 && _afterPress >= 2 && _afterPress - _afterEvent >= 0.5f))
                End();
        }
    }

    public void End()
    {
        if (_lines == null)
            return;
        var work = (Folder: folder, Name: _name, Text: _lines.ToString());
        _lines = null;
        _manualLeft = 0;
        _afterPress = -1;
        _afterEvent = -1;
        _preparingNext = false;
        Task.Factory.StartNew(static state =>
        {
            var (directory, name, contents) = ((string Folder, string Name, string Text))state!;
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, name), contents);
            }
            catch (IOException e)
            {
                Svc.Log.Warning(e, $"Jump trace {name} not written");
            }
        }, work, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
    }
}
