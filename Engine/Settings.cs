using System.IO;
using System.Text.Json;

namespace SimpleRecorder.Engine;

public enum SourceKind { Monitor, Window, Front }
public enum SignPlace { Off, TopLeft, TopRight, BottomLeft, BottomRight }
public enum RateControl { Quality, Variable, Constant }

public sealed class Settings
{
    public SourceKind Source { get; set; }
    public string? Monitor { get; set; }
    /// <summary>The game or program for SourceKind.Window. Found again by its exe when the title has changed.</summary>
    public string? WindowExe { get; set; }
    public string? WindowTitle { get; set; }
    /// <summary>GPU that grabs and scales the picture; null = automatic, see RecordingSession.PickCaptureGpu.</summary>
    public string? CaptureGpu { get; set; }
    /// <summary>0 = same as what is recorded.</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; } = 60;
    /// <summary>On an HDR monitor: compress bright highlights into the SDR video instead of clipping them at white.</summary>
    public bool KeepHdrHighlights { get; set; }
    public bool ShowCursor { get; set; } = true;

    public string Encoder { get; set; } = "";
    public string Preset { get; set; } = "";
    public RateControl RateControl { get; set; } = RateControl.Quality;
    public int Quality { get; set; } = 20;
    public int BitrateMbps { get; set; } = 40;
    public int MaxBitrateMbps { get; set; } = 60;
    public double KeyframeSeconds { get; set; } = 2;
    /// <summary>NVENC only: two passes, look-ahead, B-frames and adaptive quantisation, like OBS's defaults.</summary>
    public bool ExtraQuality { get; set; }
    public string ExtraArgs { get; set; } = "";

    /// <summary>null = whatever Windows' default output is.</summary>
    public string? DesktopDevice { get; set; }
    public string? MicDevice { get; set; }
    /// <summary>Microphone on track 1 and desktop audio on track 2, instead of the other way round. Most players only play track 1.</summary>
    public bool MicFirst { get; set; }
    public int AudioKbps { get; set; } = 256;

    public string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Recordings");
    public string Container { get; set; } = "mkv";
    public string Hotkey { get; set; } = "Ctrl+Shift+F9";
    /// <summary>Where the small "recording" light and timer appears on the recorded monitor.</summary>
    public SignPlace Sign { get; set; } = SignPlace.TopRight;

    /// <summary>What the quick setup buttons use, where that was changed from the built-in choice. Key: button name.</summary>
    public Dictionary<string, Settings>? QuickSetups { get; set; }

    /// <summary>Takes over how to record (picture, encoder, file type), but not what: monitor, sound devices, folder and key stay.</summary>
    public void TakeRecordingOptions(Settings o)
    {
        (CaptureGpu, Width, Height, Fps, ShowCursor, KeepHdrHighlights) = (o.CaptureGpu, o.Width, o.Height, o.Fps, o.ShowCursor, o.KeepHdrHighlights);
        (Encoder, Preset, RateControl, Quality) = (o.Encoder, o.Preset, o.RateControl, o.Quality);
        (BitrateMbps, MaxBitrateMbps, KeyframeSeconds, ExtraArgs) = (o.BitrateMbps, o.MaxBitrateMbps, o.KeyframeSeconds, o.ExtraArgs);
        (Container, ExtraQuality) = (o.Container, o.ExtraQuality);
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleRecorder", "settings.json");

    static readonly JsonSerializerOptions Json = new()
    { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    public static Settings Load(string path)
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    public Settings Clone() => (Settings)MemberwiseClone();
}
