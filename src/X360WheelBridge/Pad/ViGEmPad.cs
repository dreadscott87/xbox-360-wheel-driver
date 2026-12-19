using System.Runtime.CompilerServices;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Exceptions;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace X360WheelBridge.VirtualPad;

/// <summary>
/// The virtual Xbox 360 controller on ViGEmBus, through Nefarius.ViGEm.Client
/// (MIT). ViGEmBus itself (BSD-3-Clause) is a kernel driver the user installs
/// separately; both projects were retired by their author in 2023 but work.
/// </summary>
public sealed class ViGEmPad : IVirtualPad
{
    public const string InstallUrl = "https://github.com/nefarius/ViGEmBus/releases";
    public const string WingetCommand = "winget install --id ViGEm.ViGEmBus -e";

    private readonly ViGEmClient _client;
    private readonly IXbox360Controller _pad;

    public event Action<byte, byte>? Rumble;
    public event Action<byte, byte, byte>? Feedback;

    private ViGEmPad(ViGEmClient client, IXbox360Controller pad)
    {
        _client = client;
        _pad = pad;
        _pad.FeedbackReceived += (_, e) =>
        {
            Feedback?.Invoke(e.LargeMotor, e.SmallMotor, e.LedNumber);
            Rumble?.Invoke(e.LargeMotor, e.SmallMotor);
        };
    }

    public int UserIndex
    {
        get
        {
            try { return _pad.UserIndex; }
            catch { return -1; }   // not reported yet
        }
    }

    public void Submit(in PadReport report)
    {
        _pad.SetButtonsFull(report.Buttons);
        _pad.SetAxisValue(Xbox360Axis.LeftThumbX, report.LeftThumbX);
        _pad.SetSliderValue(Xbox360Slider.LeftTrigger, report.LeftTrigger);
        _pad.SetSliderValue(Xbox360Slider.RightTrigger, report.RightTrigger);
        _pad.SubmitReport();
    }

    public void Dispose()
    {
        try { _pad.Disconnect(); } catch { /* already gone */ }
        try { _client.Dispose(); } catch { }
    }

    /// <summary>
    /// Creates and plugs in the virtual controller. Never throws: on any
    /// failure (ViGEmBus missing or too old, the client library missing) it
    /// returns null and says why, so the bridge carries on without it.
    /// </summary>
    public static IVirtualPad? TryCreate(out string message)
    {
        try
        {
            return CreateCore(out message);
        }
        catch (Exception ex)
        {
            message = Explain(ex);
            return null;
        }
    }

    /// <summary>Checks whether a virtual controller could be created, without creating one.</summary>
    public static bool Probe(out string message)
    {
        try
        {
            return ProbeCore(out message);
        }
        catch (Exception ex)
        {
            message = Explain(ex);
            return false;
        }
    }

    // Kept out of line so a missing client assembly surfaces as an exception
    // the callers above catch, not as a failure to JIT them.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IVirtualPad CreateCore(out string message)
    {
        var client = new ViGEmClient();
        try
        {
            var pad = client.CreateXbox360Controller();
            pad.AutoSubmitReport = false;
            pad.Connect();
            var result = new ViGEmPad(client, pad);
            result.Submit(PadReport.Neutral);
            message = "virtual Xbox 360 controller connected (ViGEmBus)";
            return result;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ProbeCore(out string message)
    {
        using var client = new ViGEmClient();
        message = "ViGEmBus is installed and answering";
        return true;
    }

    private static string Explain(Exception ex) => ex switch
    {
        VigemBusNotFoundException =>
            $"ViGEmBus is not installed, so there is no virtual Xbox 360 controller. Install it from {InstallUrl} " +
            $"or with: {WingetCommand}",
        VigemBusVersionMismatchException =>
            $"ViGEmBus is too old for this client. Install the current release from {InstallUrl}.",
        VigemBusAccessFailedException =>
            "ViGEmBus is installed but could not be opened (access denied?).",
        // The client embeds its native ViGEmClient.dll (Costura) and unpacks
        // it at run time; a failure there shows up as one of these.
        FileNotFoundException or FileLoadException or TypeLoadException or DllNotFoundException
            or BadImageFormatException or EntryPointNotFoundException =>
            $"the ViGEm client library could not be loaded ({ex.GetType().Name}: {ex.Message}).",
        _ => $"the virtual controller could not be created: {ex.GetType().Name}: {ex.Message}",
    };
}
