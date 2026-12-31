using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MaiTape.Core.Config;

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _configDirectory;
    private readonly string _configPath;

    public AppConfig Current { get; private set; }
    public string ConfigPath => _configPath;

    public event EventHandler<AppConfig>? ConfigSaved;

    public ConfigService(string? customConfigPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customConfigPath))
        {
            _configPath = customConfigPath;
            _configDirectory = Path.GetDirectoryName(customConfigPath)
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mai-Tape");
        }
        else
        {
            _configDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Mai-Tape");
            _configPath = Path.Combine(_configDirectory, "config.json");
        }

        Current = LoadOrCreate();
    }

    public AppConfig LoadOrCreate()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                string json = File.ReadAllText(_configPath);
                AppConfig? loaded = JsonSerializer.Deserialize<AppConfig>(json, SerializerOptions);
                if (loaded is not null)
                {
                    Normalize(loaded);
                    Current = loaded;
                    return Current;
                }
            }
        }
        catch
        {
            // Si el JSON está corrupto o ilegible, restauramos valores seguros por defecto.
        }

        var defaults = new AppConfig();
        Normalize(defaults);
        Current = defaults;
        Save(defaults);
        return Current;
    }

    public void Save() => Save(Current);

    public void Save(AppConfig config)
    {
        Normalize(config);
        Current = config;

        Directory.CreateDirectory(_configDirectory);
        string tempPath = Path.Combine(_configDirectory, $"config.{Guid.NewGuid():N}.tmp");
        string json = JsonSerializer.Serialize(config, SerializerOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _configPath, overwrite: true);

        EnsureOutputDirectoryExists(config.OutputDirectory);
        ConfigSaved?.Invoke(this, config);
    }

    public static void EnsureOutputDirectoryExists(string outputDirectory)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
            }
        }
        catch
        {
            // No bloquear el guardado de configuración si la ruta externa no está montada.
        }
    }

    private static void Normalize(AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.OutputDirectory) || !IsValidDirectoryPath(config.OutputDirectory))
        {
            config.OutputDirectory = AppConfig.GetDefaultOutputDirectory();
        }

        config.Video ??= new VideoSettings();
        config.Audio ??= new AudioSettings();
        config.ReplayBuffer ??= new ReplayBufferSettings();
        config.Discord ??= new DiscordSettings();
        config.Hotkeys ??= new HotkeySettings();
        config.Overlay ??= new OverlaySettings();
        config.Overlay.CapturePosition = SanitizeWidgetPosition(config.Overlay.CapturePosition);
        config.Overlay.AudioPosition = SanitizeWidgetPosition(config.Overlay.AudioPosition);
        config.Overlay.ClipsPosition = SanitizeWidgetPosition(config.Overlay.ClipsPosition);

        if (!Enum.IsDefined(config.OverlayCorner))
        {
            config.OverlayCorner = OverlayCorner.BottomRight;
        }

        if (!Enum.IsDefined(config.RecordingIndicatorCorner))
        {
            config.RecordingIndicatorCorner = OverlayCorner.TopRight;
        }

        if (!Enum.IsDefined(config.NotificationSoundPack))
        {
            config.NotificationSoundPack = SoundPack.Classic;
        }

        if (!Enum.IsDefined(config.Video.ResolutionScale))
        {
            config.Video.ResolutionScale = ResolutionScale.Native;
        }

        if (!Enum.IsDefined(config.Video.RateControl))
        {
            config.Video.RateControl = RateControlMode.Vbr;
        }

        if (!Enum.IsDefined(config.Video.Encoder))
        {
            config.Video.Encoder = EncoderPreference.Auto;
        }

        config.Hotkeys.SaveReplay = SanitizeHotkey(config.Hotkeys.SaveReplay, new HotkeyBinding(HotkeyModifiers.Alt, 0x79));
        config.Hotkeys.ToggleFullscreen = SanitizeHotkey(config.Hotkeys.ToggleFullscreen, new HotkeyBinding(HotkeyModifiers.Alt, 0x78));
        config.Hotkeys.ToggleActiveWindow = SanitizeHotkey(config.Hotkeys.ToggleActiveWindow, new HotkeyBinding(HotkeyModifiers.Alt, 0x77));
        config.Hotkeys.ToggleSelectedWindow = SanitizeHotkey(config.Hotkeys.ToggleSelectedWindow, new HotkeyBinding(HotkeyModifiers.Alt, 0x76));
        config.Hotkeys.ToggleOverlay = SanitizeHotkey(config.Hotkeys.ToggleOverlay, new HotkeyBinding(HotkeyModifiers.Alt, 0x47));

        config.Video.Fps = config.Video.Fps switch
        {
            <= 30 => 30,
            <= 60 => 60,
            <= 90 => 90,
            _ => 120
        };
        config.Video.BitrateKbps = Math.Clamp(config.Video.BitrateKbps, 2000, 50000);
        config.Video.QualityLevel = Math.Clamp(config.Video.QualityLevel, 1, 100);
        config.Video.KeyframeIntervalSeconds = Math.Clamp(config.Video.KeyframeIntervalSeconds, 1, 10);

        config.Audio.SystemAudioVolume = Math.Clamp(config.Audio.SystemAudioVolume, 0.0, 2.0);
        config.Audio.MicrophoneVolume = Math.Clamp(config.Audio.MicrophoneVolume, 0.0, 2.0);
        config.Audio.AudioBitrateKbps = config.Audio.AudioBitrateKbps switch
        {
            <= 96 => 96,
            <= 128 => 128,
            <= 192 => 192,
            _ => 256
        };

        config.ReplayBuffer.DurationSeconds = Math.Clamp(config.ReplayBuffer.DurationSeconds, 10, 180);
        config.Discord.TargetSizeMb = Math.Clamp(config.Discord.TargetSizeMb, 5.0, 1024.0);
        config.Discord.AutoCompressMaxDurationSeconds = config.Discord.AutoCompressMaxDurationSeconds switch
        {
            <= 0 => 0,
            <= 30 => 30,
            <= 60 => 60,
            <= 120 => 120,
            <= 180 => 180,
            <= 300 => 300,
            _ => 600
        };
    }

    private static OverlayWidgetPosition SanitizeWidgetPosition(OverlayWidgetPosition? position)
    {
        position ??= new OverlayWidgetPosition();
        if (position.X.HasValue && (double.IsNaN(position.X.Value) || double.IsInfinity(position.X.Value)))
        {
            position.X = null;
        }

        if (position.Y.HasValue && (double.IsNaN(position.Y.Value) || double.IsInfinity(position.Y.Value)))
        {
            position.Y = null;
        }

        return position;
    }

    private static bool IsValidDirectoryPath(string path)
    {
        try
        {
            if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return false;
            }

            string full = Path.GetFullPath(path);
            return !string.IsNullOrWhiteSpace(full);
        }
        catch
        {
            return false;
        }
    }

    private static HotkeyBinding SanitizeHotkey(HotkeyBinding? binding, HotkeyBinding fallback)
    {
        if (binding is null)
        {
            return fallback;
        }

        const HotkeyModifiers validMask =
            HotkeyModifiers.Alt | HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.Win;

        binding.Modifiers &= validMask;

        uint vk = binding.VirtualKey;
        bool isModifierOnly = vk is (>= 0x10 and <= 0x12) or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);
        if (isModifierOnly || vk > 0xFF)
        {
            binding.Modifiers = HotkeyModifiers.None;
            binding.VirtualKey = 0;
        }

        return binding;
    }
}
