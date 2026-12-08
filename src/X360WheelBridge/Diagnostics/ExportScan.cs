namespace X360WheelBridge.Diagnostics;

/// <summary>
/// Lists the export table of Windows' XInput DLLs, including the exports that
/// have an ordinal but no name.
/// </summary>
/// <remarks>
/// The Xbox 360's own output call carried a parameter the public Windows API
/// does not have:
///
///   Windows:  XInputSetState(DWORD userIndex, XINPUT_VIBRATION* vibration)
///   Xbox 360: XamInputSetState(userIndex, DWORD unk, XINPUT_VIBRATION* vibration)
///
/// XInput has always shipped undocumented exports that are reachable only by
/// ordinal - XInputGetStateEx at ordinal 100 is how anything reads the Guide
/// button. If a set-state variant carrying that extra parameter also exists,
/// it would be here, unnamed. This dumps the table so that can be checked
/// rather than assumed.
/// </remarks>
public static class ExportScan
{
    /// <summary>Ordinals documented by reverse engineering over the years.</summary>
    private static readonly Dictionary<uint, string> KnownUndocumented = new()
    {
        [100] = "XInputGetStateEx - like XInputGetState, also reports the Guide button",
        [101] = "XInputWaitForGuideButton",
        [102] = "XInputCancelGuideButtonWait",
        [103] = "XInputPowerOffController",
        [104] = "XInputGetBaseBusInformation",
        [108] = "XInputGetCapabilitiesEx",
    };

    public static int Run()
    {
        Console.WriteLine();
        Console.WriteLine("XInput export tables");
        Console.WriteLine("====================");
        Console.WriteLine();
        Console.WriteLine("Looking for an undocumented set-state variant: the Xbox 360's");
        Console.WriteLine("XamInputSetState carried an extra DWORD that the public Windows");
        Console.WriteLine("XInputSetState does not have.");

        string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var libraries = new[] { "xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll" };

        bool foundAnything = false;
        foreach (string library in libraries)
        {
            string path = Path.Combine(system, library);
            if (!File.Exists(path))
                continue;

            foundAnything = true;
            Console.WriteLine();
            Console.WriteLine(path);
            Console.WriteLine(new string('-', path.Length));

            try
            {
                var exports = ReadExports(path);
                if (exports.Count == 0)
                {
                    Console.WriteLine("  No export table found.");
                    continue;
                }

                foreach (var (ordinal, name, rva) in exports.OrderBy(e => e.Ordinal))
                {
                    if (rva == 0)
                    {
                        Console.WriteLine($"  {ordinal,4}  (unused ordinal slot)");
                        continue;
                    }

                    string label = name ?? "(no name - ordinal only)";
                    string note = "";

                    if (name is null)
                    {
                        note = KnownUndocumented.TryGetValue(ordinal, out string? known)
                            ? "   <- " + known
                            : "   <- UNKNOWN, worth investigating";
                    }

                    Console.WriteLine($"  {ordinal,4}  {label,-40}{note}");
                }

                var unknown = exports
                    .Where(e => e.Rva != 0 && e.Name is null && !KnownUndocumented.ContainsKey(e.Ordinal))
                    .ToList();

                Console.WriteLine();
                Console.WriteLine(unknown.Count == 0
                    ? "  Every unnamed export is already accounted for. No unknown entry point here."
                    : $"  {unknown.Count} unnamed export(s) not previously documented: " +
                      string.Join(", ", unknown.Select(e => e.Ordinal)));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  Could not read the export table: {ex.Message}");
            }
        }

        if (!foundAnything)
            Console.WriteLine("  No XInput DLL found in the system directory.");

        Console.WriteLine();
        Console.WriteLine("Note: an unnamed export tells you an entry point exists, not what its");
        Console.WriteLine("parameters are. Calling one with a guessed signature can crash the");
        Console.WriteLine("process - which is survivable here, but do it deliberately.");
        return 0;
    }

    // -----------------------------------------------------------------------

    public static List<(uint Ordinal, string? Name, uint Rva)> ReadExports(string path)
    {
        byte[] image = File.ReadAllBytes(path);
        var results = new List<(uint, string?, uint)>();

        // DOS header -> PE header.
        if (image.Length < 0x40 || image[0] != 'M' || image[1] != 'Z')
            throw new BadImageFormatException("Not a PE file.");

        int peOffset = BitConverter.ToInt32(image, 0x3C);
        if (peOffset <= 0 || peOffset + 24 > image.Length)
            throw new BadImageFormatException("Bad PE header offset.");
        if (BitConverter.ToUInt32(image, peOffset) != 0x00004550) // "PE\0\0"
            throw new BadImageFormatException("Missing PE signature.");

        int coff = peOffset + 4;
        ushort sectionCount = BitConverter.ToUInt16(image, coff + 2);
        ushort optionalHeaderSize = BitConverter.ToUInt16(image, coff + 16);
        int optional = coff + 20;

        // The export directory is data directory 0, but its offset within the
        // optional header depends on PE32 vs PE32+.
        ushort magic = BitConverter.ToUInt16(image, optional);
        int dataDirectories = magic == 0x20B ? optional + 112 : optional + 96;

        uint exportRva = BitConverter.ToUInt32(image, dataDirectories);
        if (exportRva == 0)
            return results;

        int sectionTable = optional + optionalHeaderSize;
        int RvaToOffset(uint rva)
        {
            for (int i = 0; i < sectionCount; i++)
            {
                int header = sectionTable + i * 40;
                uint virtualAddress = BitConverter.ToUInt32(image, header + 12);
                uint rawSize = BitConverter.ToUInt32(image, header + 16);
                uint rawPointer = BitConverter.ToUInt32(image, header + 20);
                if (rva >= virtualAddress && rva < virtualAddress + rawSize)
                    return (int)(rawPointer + (rva - virtualAddress));
            }
            throw new BadImageFormatException($"RVA 0x{rva:X} is outside every section.");
        }

        int export = RvaToOffset(exportRva);
        uint ordinalBase = BitConverter.ToUInt32(image, export + 16);
        uint functionCount = BitConverter.ToUInt32(image, export + 20);
        uint nameCount = BitConverter.ToUInt32(image, export + 24);
        uint functionsRva = BitConverter.ToUInt32(image, export + 28);
        uint namesRva = BitConverter.ToUInt32(image, export + 32);
        uint nameOrdinalsRva = BitConverter.ToUInt32(image, export + 36);

        // Names are a sparse overlay on the function table: every export has an
        // ordinal, only some have a name.
        var ordinalToName = new Dictionary<uint, string>();
        if (nameCount > 0)
        {
            int names = RvaToOffset(namesRva);
            int nameOrdinals = RvaToOffset(nameOrdinalsRva);

            for (uint i = 0; i < nameCount; i++)
            {
                uint nameRva = BitConverter.ToUInt32(image, names + (int)(i * 4));
                ushort index = BitConverter.ToUInt16(image, nameOrdinals + (int)(i * 2));

                int start = RvaToOffset(nameRva);
                int end = start;
                while (end < image.Length && image[end] != 0) end++;

                ordinalToName[ordinalBase + index] =
                    System.Text.Encoding.ASCII.GetString(image, start, end - start);
            }
        }

        // An ordinal range can be sparse. Unused slots have a zero address, and
        // must not be mistaken for exports that have an ordinal but no name -
        // xinput1_4 has several such holes.
        int functions = RvaToOffset(functionsRva);
        for (uint i = 0; i < functionCount; i++)
        {
            uint ordinal = ordinalBase + i;
            uint rva = BitConverter.ToUInt32(image, functions + (int)(i * 4));
            results.Add((ordinal, ordinalToName.TryGetValue(ordinal, out string? name) ? name : null, rva));
        }

        return results;
    }
}
