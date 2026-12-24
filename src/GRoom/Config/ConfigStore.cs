using System.Text.Json;
using System.Text.Json.Serialization;

namespace GRoom.Config;

/// <summary>Thread-safe JSON persistence. Camera passwords are masked towards the API.</summary>
public sealed class ConfigStore
{
    public const string Mask = "********";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;
    private readonly object _lock = new();
    private RoomConfig _current;

    public string DataDir { get; }
    /// <summary>Set when the stored file was unreadable and has been moved aside.</summary>
    public string? LoadWarning { get; }

    public ConfigStore(string dataDir, string? configFile = null)
    {
        DataDir = dataDir;
        Directory.CreateDirectory(dataDir);
        _path = Path.GetFullPath(configFile ?? Path.Combine(dataDir, "config.json"));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        RoomConfig? loaded = null;
        if (File.Exists(_path))
        {
            try { loaded = JsonSerializer.Deserialize<RoomConfig>(File.ReadAllText(_path), Json)?.Normalize(); }
            catch (JsonException ex)
            {
                // Keep the admin portal reachable instead of crash-looping, but never lose the old file
                var backup = $"{_path}.broken-{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Move(_path, backup, overwrite: true);
                LoadWarning = $"{_path} is not valid ({ex.Message}). It was moved to {backup}; starting with defaults.";
            }
        }
        _current = loaded ?? RoomConfig.CreateDefault();
        if (loaded is null) Persist(_current);
    }

    /// <summary>A private copy; changing it has no effect until <see cref="Save"/>.</summary>
    public RoomConfig Current { get { lock (_lock) return Clone(_current); } }

    public RoomConfig GetMasked()
    {
        var c = Current;
        foreach (var cam in c.Cameras)
            if (!string.IsNullOrEmpty(cam.Password)) cam.Password = Mask;
        return c;
    }

    public void Save(RoomConfig incoming)
    {
        lock (_lock)
        {
            var next = Clone(incoming).Normalize();
            foreach (var cam in next.Cameras.Where(c => c.Password == Mask))
                cam.Password = _current.Cameras.FirstOrDefault(o => o.Id == cam.Id)?.Password ?? "";
            Persist(next);
            _current = next;
        }
    }

    /// <summary>Atomic read-modify-write.</summary>
    public void Update(Action<RoomConfig> change)
    {
        lock (_lock)
        {
            var next = Clone(_current);
            change(next);
            Save(next);
        }
    }

    private void Persist(RoomConfig cfg)
    {
        // Create the temp file with 0600 from the start: it contains camera passwords
        var tmp = _path + ".tmp";
        File.Delete(tmp);
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(tmp, opts))
        {
            JsonSerializer.Serialize(fs, cfg, Json);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, _path, overwrite: true);
    }

    private static RoomConfig Clone(RoomConfig c) =>
        JsonSerializer.Deserialize<RoomConfig>(JsonSerializer.Serialize(c, Json), Json)!;
}
