using System.Text.Json;
using System.Text.Json.Serialization;

namespace MeetRoom.Config;

/// <summary>Participants/Presentation = Meet-Instanzen, Calendar = Touch-Bedienung am Raum-PC, Info = Türschild/Raum-Info (nur Anzeige).</summary>
public enum ScreenRole { Participants, Presentation, Calendar, Info }
public enum AudioInputKind { PulseSource, Aes67Rtp }

/// <summary>Gesamte Raumkonfiguration – wird als JSON in DataDir/config.json persistiert und im Admin-Portal gepflegt.</summary>
public sealed class RoomConfig
{
    public string RoomName { get; set; } = "Besprechungsraum";
    public string XDisplay { get; set; } = ":0";
    public string ChromePath { get; set; } = "/usr/bin/google-chrome";
    public string MeetLanguage { get; set; } = "de";
    public CalendarSettings Calendar { get; set; } = new();
    public List<CameraConfig> Cameras { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public List<ScreenConfig> Screens { get; set; } = new();
    /// <summary>Externe Bediengeräte (Raum-Tablet, Türschild-Tablet), die per Token auf Touch-/Info-Seite zugreifen.</summary>
    public List<PanelDevice> Panels { get; set; } = new();
    public MeetSettings Meet { get; set; } = new();
    public InfoSettings Info { get; set; } = new();

    public static RoomConfig CreateDefault() => new()
    {
        Cameras =
        {
            new CameraConfig { Id = "cam1", Name = "PTZ Raum", Ip = "192.168.10.50", Device = "/dev/video10", Label = "MeetRoom Cam 1" },
            new CameraConfig { Id = "cam2", Name = "Kamera 2", Ip = "192.168.10.51", Device = "/dev/video11", Label = "MeetRoom Cam 2" },
        },
        Audio = new AudioSettings
        {
            Inputs =
            {
                new AudioInputConfig { Id = "usb", Name = "USB Sprechermikrofon", Kind = AudioInputKind.PulseSource },
                new AudioInputConfig { Id = "stem", Name = "Shure Stem Hub", Kind = AudioInputKind.PulseSource, Ip = "192.168.10.60" },
            }
        },
        Screens =
        {
            new ScreenConfig { Role = ScreenRole.Participants, X = 0,    Width = 1920, Height = 1080, DebugPort = 9301, CameraId = "cam1", MicEnabled = true,  AudioOutput = true },
            new ScreenConfig { Role = ScreenRole.Presentation, X = 1920, Width = 1920, Height = 1080, DebugPort = 9302, CameraId = "cam2", MicEnabled = false, AudioOutput = false },
            new ScreenConfig { Role = ScreenRole.Calendar,     X = 3840, Width = 1920, Height = 1080, DebugPort = 9303 },
        }
    };
}

public enum PanelKind { Touch, Info }

public sealed class PanelDevice
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "";
    public PanelKind Kind { get; set; } = PanelKind.Touch;
    /// <summary>Geheimes Token; das Tablet öffnet /touch/?token=… bzw. /info/?token=…</summary>
    public string Token { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class InfoSettings
{
    /// <summary>Titel der Termine auf dem Info-Screen zeigen (sonst nur „Belegt“). Private Termine sind immer anonym.</summary>
    public bool ShowTitles { get; set; } = true;
    public bool ShowOrganizer { get; set; } = true;
    /// <summary>Wie viele Tage voraus der Info-Screen zeigt (1 = nur heute).</summary>
    public int DaysAhead { get; set; } = 5;
}

public sealed class CalendarSettings
{
    public bool Enabled { get; set; }
    /// <summary>Ressourcen-Kalender des Raums, z. B. c_188...@resource.calendar.google.com</summary>
    public string CalendarId { get; set; } = "";
    /// <summary>Workspace-User, den das Service-Konto per Domain-Wide-Delegation impersoniert.</summary>
    public string ImpersonateUser { get; set; } = "";
    /// <summary>Pfad zur Service-Account-JSON-Datei.</summary>
    public string ServiceAccountJsonPath { get; set; } = "/var/lib/meetroom/service-account.json";
}

public sealed class CameraConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Ip { get; set; } = "";
    public int Port { get; set; } = 554;
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = "";
    /// <summary>Platzhalter: {user} {pass} {ip} {port}</summary>
    public string RtspUrl { get; set; } = "rtsp://{user}:{pass}@{ip}:{port}/stream1";
    public string Transport { get; set; } = "tcp";
    /// <summary>v4l2loopback-Gerät, in das ffmpeg schreibt und das Chrome als Webcam sieht.</summary>
    public string Device { get; set; } = "/dev/video10";
    /// <summary>Muss dem card_label von v4l2loopback entsprechen – darüber wählt der Browser die Kamera.</summary>
    public string Label { get; set; } = "MeetRoom Cam 1";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 30;

    public string BuildRtspUrl() => RtspUrl
        .Replace("{user}", Uri.EscapeDataString(Username ?? ""))
        .Replace("{pass}", Uri.EscapeDataString(Password ?? ""))
        .Replace("{ip}", Ip)
        .Replace("{port}", Port.ToString());
}

public sealed class AudioSettings
{
    public List<AudioInputConfig> Inputs { get; set; } = new();
    /// <summary>PulseAudio/PipeWire-Sink für die Raumlautsprecher (leer = Systemstandard).</summary>
    public string OutputSink { get; set; } = "";
    /// <summary>WebRTC-AEC in PipeWire. Aus lassen, wenn nur der Stem Hub (eigene AEC) genutzt wird.</summary>
    public bool EchoCancel { get; set; } = true;
}

public sealed class AudioInputConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public AudioInputKind Kind { get; set; } = AudioInputKind.PulseSource;
    /// <summary>Für PulseSource: Name der Quelle (pactl list sources short), z. B. USB-Mic, Stem Hub USB oder Dante AVIO USB.</summary>
    public string PulseSource { get; set; } = "";
    /// <summary>IP des Geräts (Dokumentation/Ping, bei RTP optional Unicast-Quelle).</summary>
    public string Ip { get; set; } = "";
    /// <summary>Für Aes67Rtp: Multicast-Gruppe (oder 0.0.0.0 für Unicast) + Port.</summary>
    public string MulticastGroup { get; set; } = "239.69.0.1";
    public int Port { get; set; } = 5004;
    public int Channels { get; set; } = 1;
    public int PayloadType { get; set; } = 97;
    public string Encoding { get; set; } = "L24";
    public int SampleRate { get; set; } = 48000;
    public int VolumePercent { get; set; } = 100;
}

public sealed class ScreenConfig
{
    public ScreenRole Role { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int DebugPort { get; set; }
    public string? CameraId { get; set; }
    public bool MicEnabled { get; set; }
    public bool AudioOutput { get; set; }
}

public sealed class MeetSettings
{
    public int AdmissionTimeoutSeconds { get; set; } = 300;
    public int AutoLeaveMinutesAfterEnd { get; set; } = 10;
    public string ParticipantsLayout { get; set; } = "Tiled";
    public string PresentationLayout { get; set; } = "Spotlight";
    public int StartMinutesBefore { get; set; } = 10;
}

/// <summary>Thread-sichere JSON-Persistenz. Passwörter werden über die API maskiert.</summary>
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
    public event Action<RoomConfig>? Changed;

    public ConfigStore(string dataDir)
    {
        DataDir = dataDir;
        Directory.CreateDirectory(dataDir);
        _path = Path.Combine(dataDir, "config.json");
        if (File.Exists(_path))
            _current = JsonSerializer.Deserialize<RoomConfig>(File.ReadAllText(_path), Json) ?? RoomConfig.CreateDefault();
        else
        {
            _current = RoomConfig.CreateDefault();
            Persist(_current);
        }
    }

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
            // Maskierte Passwörter durch gespeicherte ersetzen
            foreach (var cam in incoming.Cameras.Where(c => c.Password == Mask))
                cam.Password = _current.Cameras.FirstOrDefault(o => o.Id == cam.Id)?.Password ?? "";
            Persist(incoming);
            _current = Clone(incoming);
        }
        Changed?.Invoke(Current);
    }

    private void Persist(RoomConfig cfg)
    {
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Json));
        File.Move(tmp, _path, overwrite: true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static RoomConfig Clone(RoomConfig c) =>
        JsonSerializer.Deserialize<RoomConfig>(JsonSerializer.Serialize(c, Json), Json)!;
}
