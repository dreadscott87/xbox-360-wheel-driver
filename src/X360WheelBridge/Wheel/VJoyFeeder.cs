using X360WheelBridge.Native;

namespace X360WheelBridge.Wheel;

/// <summary>
/// Owns the vJoy device and pushes control values into it, skipping writes
/// whose value has not changed.
/// </summary>
public sealed class VJoyFeeder : IDisposable
{
    private readonly uint _deviceId;
    private readonly Dictionary<uint, int> _lastAxis = new();
    private readonly bool[] _lastButtons = new bool[129];
    private int _lastPov = -2;
    private bool _acquired;

    public VJoyFeeder(uint deviceId) => _deviceId = deviceId;

    public uint DeviceId => _deviceId;
    public bool HasFfb { get; private set; }
    public int ButtonCount { get; private set; }
    public int DiscretePovCount { get; private set; }

    /// <summary>Acquires the device, or explains why it could not be acquired.</summary>
    public bool Acquire(out string error)
    {
        error = "";
        VJoy.EnsureResolverInstalled();

        if (!VJoy.vJoyEnabled())
        {
            error = "the vJoy driver is not installed or not enabled. Install vJoy 2.2.2.0 (see README).";
            return false;
        }

        var status = VJoy.GetVJDStatus(_deviceId);
        switch (status)
        {
            case VjdStat.Own:
            case VjdStat.Free:
                break;
            case VjdStat.Busy:
                error = $"vJoy device {_deviceId} is owned by another application. Close it, or pick a different " +
                        "VJoyDeviceId in the config file.";
                return false;
            case VjdStat.Miss:
                error = $"vJoy device {_deviceId} does not exist. Create and enable it in vJoyConf.";
                return false;
            default:
                error = $"vJoy device {_deviceId} is in an unknown state.";
                return false;
        }

        if (!VJoy.AcquireVJD(_deviceId))
        {
            error = $"could not acquire vJoy device {_deviceId}.";
            return false;
        }

        _acquired = true;
        VJoy.ResetVJD(_deviceId);

        ButtonCount = VJoy.GetVJDButtonNumber(_deviceId);
        DiscretePovCount = VJoy.GetVJDDiscPovNumber(_deviceId);
        HasFfb = VJoy.IsDeviceFfb(_deviceId);
        return true;
    }

    /// <summary>Reports which of the requested axes the device actually has.</summary>
    public bool CheckAxis(uint usage, out int min, out int max)
    {
        min = 0;
        max = VJoy.AxisMax;
        if (usage == 0)
            return true;
        if (!VJoy.GetVJDAxisExist(_deviceId, usage))
            return false;

        VJoy.GetVJDAxisMin(_deviceId, usage, out min);
        VJoy.GetVJDAxisMax(_deviceId, usage, out max);
        return true;
    }

    public void SetAxis(uint usage, int value)
    {
        if (usage == 0)
            return;
        if (_lastAxis.TryGetValue(usage, out int previous) && previous == value)
            return;
        _lastAxis[usage] = value;
        VJoy.SetAxis(value, _deviceId, usage);
    }

    public void SetButton(int number, bool pressed)
    {
        if (number < 1 || number > ButtonCount || number >= _lastButtons.Length)
            return;
        if (_lastButtons[number] == pressed)
            return;
        _lastButtons[number] = pressed;
        VJoy.SetBtn(pressed, _deviceId, (byte)number);
    }

    /// <summary>Discrete POV: -1 for centred, otherwise 0=N, 1=E, 2=S, 3=W.</summary>
    public void SetPov(int value)
    {
        if (DiscretePovCount < 1 || _lastPov == value)
            return;
        _lastPov = value;
        VJoy.SetDiscPov(value, _deviceId, 1);
    }

    public void Dispose()
    {
        if (!_acquired)
            return;
        try
        {
            VJoy.ResetVJD(_deviceId);
            VJoy.RelinquishVJD(_deviceId);
        }
        catch
        {
            // Nothing useful to do if the driver went away first.
        }
        _acquired = false;
    }
}
