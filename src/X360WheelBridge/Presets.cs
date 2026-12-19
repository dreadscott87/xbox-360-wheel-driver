using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace X360WheelBridge;

/// <summary>
/// `WheelBridge preset &lt;name&gt;`: the tuning presets in presets/*.json
/// (embedded in the exe, so the single-file build carries them), merged into
/// the user's config. Only the keys a preset names change; everything else
/// in the config file is kept. The old file is saved as config.json.bak.
/// </summary>
public static class Presets
{
    private const string ResourcePrefix = "WheelBridge.presets.";

    private static readonly JsonDocumentOptions DocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Names of the built-in presets.</summary>
    public static IReadOnlyList<string> Names() =>
        typeof(Presets).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))
            .Select(n => n[ResourcePrefix.Length..^".json".Length])
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>A built-in preset's text, or a .json file's if <paramref name="nameOrPath"/> is a path; null if neither.</summary>
    public static string? Find(string nameOrPath)
    {
        if (nameOrPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && File.Exists(nameOrPath))
            return File.ReadAllText(nameOrPath);
        string? resource = typeof(Presets).Assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.Equals(ResourcePrefix + nameOrPath + ".json", StringComparison.OrdinalIgnoreCase));
        if (resource is null)
            return null;
        using var stream = typeof(Presets).Assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Merges <paramref name="presetJson"/> into <paramref name="configJson"/>
    /// (null or empty = a config of defaults). Keys match case-insensitively
    /// and keep the config's spelling. Throws on a key no config section has,
    /// so a typo in a preset cannot be silently ignored.
    /// </summary>
    public static string Merge(string? configJson, string presetJson)
    {
        var preset = JsonNode.Parse(presetJson, documentOptions: DocOptions) as JsonObject
                     ?? throw new InvalidDataException("A preset must be a JSON object.");
        CheckKeys(preset, typeof(AppConfig), "");
        var target = string.IsNullOrWhiteSpace(configJson)
            ? JsonNode.Parse(JsonSerializer.Serialize(new AppConfig(), AppConfig.Options))!.AsObject()
            : JsonNode.Parse(configJson, documentOptions: DocOptions) as JsonObject
              ?? throw new InvalidDataException("The config file is not a JSON object.");
        MergeInto(target, preset);
        string merged = target.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        // Must still load as a config.
        _ = JsonSerializer.Deserialize<AppConfig>(merged, AppConfig.Options) ?? throw new InvalidDataException("The merged config is empty.");
        return merged;
    }

    /// <summary>Reads the merged result back as a config, validated.</summary>
    public static AppConfig Load(string json)
    {
        var config = JsonSerializer.Deserialize<AppConfig>(json, AppConfig.Options)!;
        config.Validate();
        return config;
    }

    /// <summary>Applies a preset to the config file at <paramref name="configPath"/>; returns the keys set.</summary>
    public static int Apply(string configPath, string presetJson, out string backup)
    {
        string? existing = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
        string merged = Merge(existing, presetJson);
        backup = "";
        string? folder = Path.GetDirectoryName(Path.GetFullPath(configPath));
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);
        if (existing is not null)
        {
            backup = configPath + ".bak";
            File.WriteAllText(backup, existing);
        }
        File.WriteAllText(configPath, merged);
        return CountLeaves(JsonNode.Parse(presetJson, documentOptions: DocOptions)!);
    }

    private static void MergeInto(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source.ToList())
        {
            string name = target.Select(p => p.Key).FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key;
            if (value is JsonObject sub && target[name] is JsonObject existing)
                MergeInto(existing, sub);
            else
                target[name] = value?.DeepClone();
        }
    }

    private static void CheckKeys(JsonObject node, Type type, string path)
    {
        foreach (var (key, value) in node)
        {
            var property = type.GetProperty(key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (property is null || !property.CanWrite)
                throw new InvalidDataException($"Unknown setting \"{path}{key}\" in the preset.");
            if (value is JsonObject sub)
                CheckKeys(sub, property.PropertyType, $"{path}{key}.");
        }
    }

    private static int CountLeaves(JsonNode node) =>
        node is JsonObject o ? o.Sum(p => p.Value is null ? 1 : CountLeaves(p.Value)) : 1;
}
