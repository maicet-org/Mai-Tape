using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace MaiTape.Core.Config;

public enum ResolutionScale
{
    Native,
    P1080,
    P720,
    P480
}

public enum RateControlMode
{
    Vbr,
    Cbr,
    Quality
}

public enum EncoderPreference
{
    Auto,
    Hardware,
    Software
}

public enum HotkeyAction
{
    SaveReplay,
    ToggleFullscreen,
    ToggleActiveWindow,
    ToggleSelectedWindow,
    ToggleOverlay
}

public enum OverlayCorner
{
    BottomRight,
    TopRight,
    BottomLeft,
    TopLeft
}

public enum SoundPack
{
    Classic,
    Soft,
    Minimal,
    Crystal
}

[Flags]
public enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008
}

public sealed class HotkeyBinding : IEquatable<HotkeyBinding>
{
    public HotkeyModifiers Modifiers { get; set; }
    public uint VirtualKey { get; set; }

    [JsonIgnore]
    public bool IsEmpty => VirtualKey == 0;

    [JsonIgnore]
    public string DisplayText
    {
        get
        {
            if (IsEmpty)
            {
                return "Sin asignar";
            }

            var parts = new List<string>(5);
            if (Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
            parts.Add(FormatVirtualKey(VirtualKey));
            return string.Join(" + ", parts);
        }
    }

    public HotkeyBinding()
    {
    }

    public HotkeyBinding(HotkeyModifiers modifiers, uint virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    public HotkeyBinding Clone() => new(Modifiers, VirtualKey);

    public bool Equals(HotkeyBinding? other)
    {
        if (other is null) return false;
        return Modifiers == other.Modifiers && VirtualKey == other.VirtualKey;
    }

    public override bool Equals(object? obj) => obj is HotkeyBinding other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Modifiers, VirtualKey);

    private static string FormatVirtualKey(uint vk)
    {
        if (vk is >= 0x30 and <= 0x39)
        {
            return ((char)vk).ToString();
        }

        if (vk is >= 0x41 and <= 0x5A)
        {
            return ((char)vk).ToString();
        }

        if (vk is >= 0x70 and <= 0x87)
        {
            return $"F{vk - 0x6F}";
        }

        if (vk is >= 0x60 and <= 0x69)
        {
            return $"Num {vk - 0x60}";
        }

        return vk switch
        {
            0x20 => "Espacio",
            0x2C => "ImprPant",
            0x13 => "Pausa",
            0x2D => "Insert",
            0x2E => "Supr",
            0x24 => "Inicio",
            0x23 => "Fin",
            0x21 => "RePág",
            0x22 => "AvPág",
            0x6A => "Num *",
            0x6B => "Num +",
            0x6D => "Num -",
            0x6E => "Num .",
            0x6F => "Num /",
            0x91 => "Bloq Despl",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "Ñ",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            _ => KeyInterop.KeyFromVirtualKey((int)vk).ToString()
        };
    }
}

public sealed class VideoSettings
{
    public int Fps { get; set; } = 60;
    public ResolutionScale ResolutionScale { get; set; } = ResolutionScale.Native;
    public RateControlMode RateControl { get; set; } = RateControlMode.Vbr;
    public int BitrateKbps { get; set; } = 12000;
    public int QualityLevel { get; set; } = 75;
    public EncoderPreference Encoder { get; set; } = EncoderPreference.Auto;
    public int KeyframeIntervalSeconds { get; set; } = 2;
    public bool CaptureCursor { get; set; } = true;
}

public sealed class AudioSettings
{
    public bool CaptureSystemAudio { get; set; } = true;
    public double SystemAudioVolume { get; set; } = 1.0;
    public bool CaptureMicrophone { get; set; } = false;
    public double MicrophoneVolume { get; set; } = 1.0;
    public int AudioBitrateKbps { get; set; } = 160;
}

public sealed class ReplayBufferSettings
{
    public bool Enabled { get; set; } = false;
    public int DurationSeconds { get; set; } = 30;

    public double EstimateMemoryMegabytes(int videoBitrateKbps, int audioBitrateKbps)
    {
        double totalKbps = Math.Max(500, videoBitrateKbps) + Math.Max(64, audioBitrateKbps);
        return Math.Round((totalKbps * DurationSeconds) / 8192.0, 1);
    }
}

public sealed class DiscordSettings
{
    public double TargetSizeMb { get; set; } = 20.0;
    public bool AutoCompress { get; set; } = false;
    public int AutoCompressMaxDurationSeconds { get; set; } = 120;
    public bool CopyToClipboard { get; set; } = true;
    public string? FfmpegPath { get; set; }
    public bool InitialFfmpegSearchCompleted { get; set; } = false;
}

public sealed class HotkeySettings
{
    public HotkeyBinding SaveReplay { get; set; } = new(HotkeyModifiers.Alt, 0x79);         // Alt + F10
    public HotkeyBinding ToggleFullscreen { get; set; } = new(HotkeyModifiers.Alt, 0x78);   // Alt + F9
    public HotkeyBinding ToggleActiveWindow { get; set; } = new(HotkeyModifiers.Alt, 0x77); // Alt + F8
    public HotkeyBinding ToggleSelectedWindow { get; set; } = new(HotkeyModifiers.Alt, 0x76); // Alt + F7
    public HotkeyBinding ToggleOverlay { get; set; } = new(HotkeyModifiers.Alt, 0x47);      // Alt + G

    public HotkeyBinding GetBinding(HotkeyAction action) => action switch
    {
        HotkeyAction.SaveReplay => SaveReplay,
        HotkeyAction.ToggleFullscreen => ToggleFullscreen,
        HotkeyAction.ToggleActiveWindow => ToggleActiveWindow,
        HotkeyAction.ToggleSelectedWindow => ToggleSelectedWindow,
        HotkeyAction.ToggleOverlay => ToggleOverlay,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null)
    };

    public void SetBinding(HotkeyAction action, HotkeyBinding binding)
    {
        switch (action)
        {
            case HotkeyAction.SaveReplay:
                SaveReplay = binding;
                break;
            case HotkeyAction.ToggleFullscreen:
                ToggleFullscreen = binding;
                break;
            case HotkeyAction.ToggleActiveWindow:
                ToggleActiveWindow = binding;
                break;
            case HotkeyAction.ToggleSelectedWindow:
                ToggleSelectedWindow = binding;
                break;
            case HotkeyAction.ToggleOverlay:
                ToggleOverlay = binding;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, null);
        }
    }
}

public sealed class OverlayWidgetPosition
{
    public double? X { get; set; }
    public double? Y { get; set; }
}

public sealed class OverlaySettings
{
    public bool ShowCaptureWidget { get; set; } = true;
    public bool ShowAudioWidget { get; set; } = true;
    public bool ShowClipsWidget { get; set; } = true;
    public OverlayWidgetPosition CapturePosition { get; set; } = new();
    public OverlayWidgetPosition AudioPosition { get; set; } = new();
    public OverlayWidgetPosition ClipsPosition { get; set; } = new();
}

public sealed class AppConfig
{
    public string OutputDirectory { get; set; } = GetDefaultOutputDirectory();
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimizedToTray { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool PlayFeedbackSounds { get; set; } = true;
    public SoundPack NotificationSoundPack { get; set; } = SoundPack.Classic;
    public bool ShowNotifications { get; set; } = true;
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public OverlayCorner OverlayCorner { get; set; } = OverlayCorner.BottomRight;
    public bool ShowRecordingIndicator { get; set; } = true;
    public OverlayCorner RecordingIndicatorCorner { get; set; } = OverlayCorner.TopRight;
    public string? PreferredMonitorDeviceName { get; set; }

    public VideoSettings Video { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public ReplayBufferSettings ReplayBuffer { get; set; } = new();
    public DiscordSettings Discord { get; set; } = new();
    public HotkeySettings Hotkeys { get; set; } = new();
    public OverlaySettings Overlay { get; set; } = new();

    public static string GetDefaultOutputDirectory()
    {
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videos))
        {
            videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Path.Combine(videos, "Mai-Tape");
    }
}
