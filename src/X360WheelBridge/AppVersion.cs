using System.Reflection;

namespace X360WheelBridge;

/// <summary>The release version, from the assembly (csproj Version / InformationalVersion).</summary>
public static class AppVersion
{
    /// <summary>"1.0.0", without any source-revision suffix the SDK appends.</summary>
    public static string Text { get; } = Read();

    static string Read()
    {
        var asm = typeof(AppVersion).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info))
        {
            int plus = info.IndexOf('+');
            return plus >= 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "unknown";
    }
}
