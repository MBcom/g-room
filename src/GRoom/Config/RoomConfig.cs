namespace GRoom.Config;

/// <summary>Participants/Presentation = Meet instances, Calendar = touch controls on the room PC, Info = door sign / room info (display only).</summary>
public enum ScreenRole { Participants, Presentation, Calendar, Info }
public enum AudioInputKind { PulseSource, Aes67Rtp }
/// <summary>Rtsp = IP camera fed through ffmpeg into v4l2loopback, Usb = local webcam Chrome opens directly.</summary>
public enum CameraKind { Rtsp, Usb }
public enum PanelKind { Touch, Info }

/// <summary>Complete room configuration. Persisted as JSON and edited in the admin portal.</summary>
public sealed class RoomConfig
{
    public string RoomName { get; set; } = "Meeting room";
    /// <summary>Free text shown next to the room name in the admin portal, e.g. "Floor 2 · 8 seats".</summary>
    public string RoomDescription { get; set; } = "";
    /// <summary>Language of the touch, door sign and idle screens: en or de.</summary>
    public string UiLanguage { get; set; } = "en";
    public string XDisplay { get; set; } = ":0";
    /// <summary>Empty = auto-detect Google Chrome, then Chromium.</summary>
    public string ChromePath { get; set; } = "";
    public string MeetLanguage { get; set; } = "en";
    public CalendarSettings Calendar { get; set; } = new();
    public List<CameraConfig> Cameras { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public List<ScreenConfig> Screens { get; set; } = new();
    /// <summary>External devices (room tablet, door sign tablet) that access the touch/info pages with a token.</summary>
    public List<PanelDevice> Panels { get; set; } = new();
    public MeetSettings Meet { get; set; } = new();
    public InfoSettings Info { get; set; } = new();

    public static RoomConfig CreateDefault() => new()
    {
        Cameras =
        {
            new CameraConfig { Id = "cam1", Name = "PTZ camera", Ip = "192.168.10.50", Device = "/dev/video10", Label = "G-Room Cam 1" },
            new CameraConfig { Id = "cam2", Name = "Camera 2", Ip = "192.168.10.51", Device = "/dev/video11", Label = "G-Room Cam 2" },
        },
        Audio = new AudioSettings
        {
            Inputs = { new AudioInputConfig { Id = "mic1", Name = "Room microphone", Kind = AudioInputKind.PulseSource } }
        },
        Screens =
        {
            new ScreenConfig { Role = ScreenRole.Participants, X = 0,    DebugPort = 9301, CameraId = "cam1", MicEnabled = true,  AudioOutput = true },
            new ScreenConfig { Role = ScreenRole.Presentation, X = 1920, DebugPort = 9302, CameraId = "cam2", MicEnabled = false, AudioOutput = false },
            new ScreenConfig { Role = ScreenRole.Calendar,     X = 3840, DebugPort = 9303 },
        }
    };

    /// <summary>Replaces explicit JSON nulls so the rest of the code can rely on non-null members.</summary>
    internal RoomConfig Normalize()
    {
        Calendar ??= new(); Cameras ??= new(); Audio ??= new(); Audio.Inputs ??= new();
        Screens ??= new(); Panels ??= new(); Meet ??= new(); Info ??= new();
        Cameras.RemoveAll(c => c is null); Audio.Inputs.RemoveAll(i => i is null);
        Screens.RemoveAll(s => s is null); Panels.RemoveAll(p => p is null);
        return this;
    }

    /// <summary>Returns a message for the first problem that would break the room, or null.</summary>
    public string? Validate()
    {
        if (Screens.GroupBy(s => s.Role).Any(g => g.Count() > 1)) return "Each role can only be assigned to one screen";
        if (Screens.GroupBy(s => s.DebugPort).Any(g => g.Count() > 1)) return "Debug ports must be unique";
        if (Screens.Any(s => s.DebugPort is < 1024 or > 65535)) return "Debug ports must be between 1024 and 65535";
        if (Cameras.GroupBy(c => c.Id).Any(g => g.Count() > 1)) return "Camera ids must be unique";
        if (Cameras.GroupBy(c => c.Device).Any(g => g.Count() > 1)) return "Camera devices must be unique";
        return null;
    }
}

public sealed class PanelDevice
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "";
    public PanelKind Kind { get; set; } = PanelKind.Touch;
    /// <summary>Secret token; the tablet opens /touch/?token=… or /info/?token=…</summary>
    public string Token { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class InfoSettings
{
    /// <summary>Show meeting titles on the door sign (otherwise just "Busy"). Private meetings are always anonymous.</summary>
    public bool ShowTitles { get; set; } = true;
    public bool ShowOrganizer { get; set; } = true;
    /// <summary>How many days the door sign covers (1 = today only).</summary>
    public int DaysAhead { get; set; } = 5;
    /// <summary>Show the Meet code of the current meeting on the idle presentation display so people can join from a laptop.</summary>
    public bool ShowMeetCode { get; set; } = true;
}

public sealed class CalendarSettings
{
    public bool Enabled { get; set; }
    /// <summary>Resource calendar of the room, e.g. c_188...@resource.calendar.google.com</summary>
    public string CalendarId { get; set; } = "";
    /// <summary>Workspace user the service account impersonates through domain-wide delegation.</summary>
    public string ImpersonateUser { get; set; } = "";
    /// <summary>Path of the service account JSON key. Empty = service-account.json in the data directory.</summary>
    public string ServiceAccountJsonPath { get; set; } = "";
}

public sealed class CameraConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public CameraKind Kind { get; set; } = CameraKind.Rtsp;
    public string Ip { get; set; } = "";
    public int Port { get; set; } = 554;
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = "";
    /// <summary>Placeholders: {user} {pass} {ip} {port}</summary>
    public string RtspUrl { get; set; } = "rtsp://{user}:{pass}@{ip}:{port}/stream1";
    public string Transport { get; set; } = "tcp";
    /// <summary>Rtsp: v4l2loopback device ffmpeg writes to. Usb: the webcam's own device.</summary>
    public string Device { get; set; } = "/dev/video10";
    /// <summary>Must match the v4l2loopback card_label (or the webcam's name); the browser picks the camera by it.</summary>
    public string Label { get; set; } = "G-Room Cam 1";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 30;

    public string BuildRtspUrl()
    {
        var url = RtspUrl;
        // Cameras without authentication: drop the credentials part instead of sending "rtsp://:@host"
        if (string.IsNullOrEmpty(Username) && string.IsNullOrEmpty(Password)) url = url.Replace("{user}:{pass}@", "");
        // Single pass, so placeholder-like text inside a password is not expanded again
        return System.Text.RegularExpressions.Regex.Replace(url, @"\{(user|pass|ip|port)\}", m => m.Groups[1].Value switch
        {
            "user" => Uri.EscapeDataString(Username ?? ""),
            "pass" => Uri.EscapeDataString(Password ?? ""),
            "ip" => Ip,
            _ => Port.ToString()
        });
    }
}

public sealed class AudioSettings
{
    public List<AudioInputConfig> Inputs { get; set; } = new();
    /// <summary>PulseAudio/PipeWire sink of the room speakers (empty = system default).</summary>
    public string OutputSink { get; set; } = "";
    /// <summary>WebRTC AEC in PipeWire. Leave off when the microphone has its own (e.g. only a Stem Hub is used).</summary>
    public bool EchoCancel { get; set; } = true;
}

public sealed class AudioInputConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public AudioInputKind Kind { get; set; } = AudioInputKind.PulseSource;
    /// <summary>PulseSource: source name (pactl list sources short), e.g. USB microphone, Stem Hub USB or Dante AVIO USB.</summary>
    public string PulseSource { get; set; } = "";
    /// <summary>Device IP (documentation; origin address for RTP).</summary>
    public string Ip { get; set; } = "";
    /// <summary>Aes67Rtp: multicast group (or 0.0.0.0 for unicast) + port.</summary>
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
