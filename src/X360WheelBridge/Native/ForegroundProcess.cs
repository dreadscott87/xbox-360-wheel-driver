using System.Diagnostics;
using System.Runtime.InteropServices;

namespace X360WheelBridge.Native;

/// <summary>
/// The game's process name for Console auto-gain's per-game store: the
/// process owning the foreground window when the game loads its effects.
/// </summary>
public static class ForegroundProcess
{
    public const string Unknown = "default";

    // Consoles and the bridge itself are never the game.
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "WheelBridge", "WindowsTerminal", "conhost", "OpenConsole", "cmd", "powershell", "pwsh", "explorer",
    };

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>The foreground process's name, or "default" if it is unknown or not a game.</summary>
    public static string GameName()
    {
        try
        {
            IntPtr window = GetForegroundWindow();
            if (window == IntPtr.Zero)
                return Unknown;
            GetWindowThreadProcessId(window, out uint pid);
            using var process = Process.GetProcessById((int)pid);
            string name = process.ProcessName;
            return string.IsNullOrWhiteSpace(name) || NotGames.Contains(name) ? Unknown : name;
        }
        catch
        {
            return Unknown;
        }
    }
}
