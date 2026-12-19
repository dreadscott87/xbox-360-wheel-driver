using System.Text.Json;

namespace X360WheelBridge.Ffb;

/// <summary>
/// What Console auto-gain learned per game, kept between sessions in
/// %APPDATA%\WheelBridge\learned.json: { "games": { "AC2-Win64-Shipping": { "consoleP95": 0.42 } } }.
/// Never throws: a missing or broken file starts empty.
/// </summary>
public sealed class LearnedStore
{
    public sealed class GameEntry
    {
        public double ConsoleP95 { get; set; }
        public DateTime Updated { get; set; }
    }

    public sealed class FileModel
    {
        public Dictionary<string, GameEntry> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly FileModel _model;

    private LearnedStore(string path, FileModel model)
    {
        Path = path;
        _model = model;
    }

    public string Path { get; }

    public static string DefaultPath =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WheelBridge", "learned.json");

    public static LearnedStore Load(string path)
    {
        FileModel? model = null;
        try
        {
            if (File.Exists(path))
                model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path), Json);
        }
        catch
        {
            // A broken file: start again; it is only a calibration cache.
        }
        model ??= new FileModel();
        model.Games = new Dictionary<string, GameEntry>(model.Games ?? new(), StringComparer.OrdinalIgnoreCase);
        return new LearnedStore(path, model);
    }

    /// <summary>The stored p95 for <paramref name="game"/>, or null.</summary>
    public double? Get(string game) =>
        _model.Games.TryGetValue(game, out var e) && double.IsFinite(e.ConsoleP95) && e.ConsoleP95 > 0
            ? Math.Clamp(e.ConsoleP95, LoadScale.MinP95, LoadScale.MaxP95)
            : null;

    public void Set(string game, double p95)
    {
        if (!double.IsFinite(p95))
            return;
        _model.Games[game] = new GameEntry { ConsoleP95 = Math.Round(p95, 4), Updated = DateTime.UtcNow };
    }

    /// <summary>Writes the file; returns null or the error.</summary>
    public string? TrySave()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            string temp = Path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_model, Json));
            File.Move(temp, Path, overwrite: true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
