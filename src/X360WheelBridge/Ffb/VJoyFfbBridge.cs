using System.Diagnostics;
using X360WheelBridge.Native;

namespace X360WheelBridge.Ffb;

/// <summary>
/// Wires vJoy's force-feedback callback to an <see cref="FfbEngine"/>.
/// </summary>
/// <remarks>
/// vJoy's callback registration is global rather than per device, so packets
/// for other vJoy devices arrive here too and are filtered out by device ID.
/// The delegate is held in a field because vJoy keeps the raw function pointer:
/// letting it be collected would crash the callback thread.
/// </remarks>
public sealed class VJoyFfbBridge : IDisposable
{
    // Rooted for the lifetime of the process: vJoy keeps the raw function
    // pointer, so this must outlive every bridge instance.
    private static readonly FfbGenCallback NoOpCallback = (_, _) => { };

    private readonly FfbGenCallback _callback;
    private readonly FfbEngine _engine;
    private readonly int _deviceId;
    private readonly Stopwatch _clock;

    public VJoyFfbBridge(FfbEngine engine, uint deviceId, Stopwatch clock)
    {
        _engine = engine;
        _deviceId = (int)deviceId;
        _clock = clock;
        _callback = OnFfbPacket;

        VJoy.EnsureResolverInstalled();
        VJoy.FfbRegisterGenCB(_callback, IntPtr.Zero);
    }

    /// <summary>Packets received for other vJoy devices, for diagnostics.</summary>
    public long ForeignPackets { get; private set; }

    private void OnFfbPacket(IntPtr packet, IntPtr userData)
    {
        try
        {
            if (VJoy.Ffb_h_DeviceID(packet, out int deviceId) == VJoy.FfbOk && deviceId != _deviceId)
            {
                ForeignPackets++;
                return;
            }

            _engine.HandlePacket(packet, _clock.Elapsed.TotalMilliseconds);
        }
        catch
        {
            // This runs on a vJoy-owned thread; an exception escaping here
            // would tear down the process.
        }
    }

    public void Dispose()
    {
        // vJoy has no unregister entry point. Point it at a callback that does
        // nothing so late packets cannot reach a disposed engine.
        try { VJoy.FfbRegisterGenCB(NoOpCallback, IntPtr.Zero); } catch { }
    }
}
