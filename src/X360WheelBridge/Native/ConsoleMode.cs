using System.Runtime.InteropServices;

namespace X360WheelBridge.Native;

/// <summary>
/// Turns QuickEdit off for this process's console window. With QuickEdit on,
/// one click in the window starts a selection and pauses all console output,
/// which blocked the bridge and, through vJoy's FFB callback, hung the game.
/// The output path no longer blocks either way (NonBlockingConsole); this
/// keeps the window from freezing as well.
/// </summary>
public static class ConsoleMode
{
    private const int StdInputHandle = -10;
    private const uint EnableQuickEditMode = 0x0040;
    private const uint EnableExtendedFlags = 0x0080;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    /// <summary>
    /// Clears ENABLE_QUICK_EDIT_MODE and sets ENABLE_EXTENDED_FLAGS (needed
    /// for the change to stick). Best effort: false if there is no console,
    /// input is redirected, or it is not Windows. Affects only this window.
    /// </summary>
    public static bool DisableQuickEdit()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            IntPtr input = GetStdHandle(StdInputHandle);
            if (input == IntPtr.Zero || input == new IntPtr(-1))
                return false;
            if (!GetConsoleMode(input, out uint mode))
                return false;   // not a console (redirected input)
            return SetConsoleMode(input, (mode & ~EnableQuickEditMode) | EnableExtendedFlags);
        }
        catch
        {
            return false;
        }
    }
}
