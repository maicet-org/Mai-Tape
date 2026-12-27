using System.IO;
using System.Media;

namespace MaiTape.Core.System;

public enum SoundCue
{
    None,
    StartRecording,
    StopRecording,
    ClipSaved,
    ToggleOn,
    ToggleOff,
    Error
}

public static class SoundFeedbackService
{
    private const int SampleRate = 44100;
    private static readonly object PlaybackLock = new();

    private static readonly Dictionary<SoundCue, byte[]> CueBuffers = new()
    {
        [SoundCue.StartRecording] = BuildSequence(
            (587.33, 65, 0.20),
            (0, 14, 0),
            (880.00, 90, 0.20)),
        [SoundCue.StopRecording] = BuildSequence(
            (783.99, 60, 0.18),
            (0, 14, 0),
            (523.25, 95, 0.18)),
        [SoundCue.ClipSaved] = BuildSequence(
            (659.25, 55, 0.18),
            (0, 12, 0),
            (880.00, 55, 0.19),
            (0, 12, 0),
            (1174.66, 100, 0.20)),
        [SoundCue.ToggleOn] = BuildSequence((659.25, 65, 0.15)),
        [SoundCue.ToggleOff] = BuildSequence((493.88, 65, 0.15)),
        [SoundCue.Error] = BuildSequence(
            (329.63, 60, 0.16),
            (0, 18, 0),
            (261.63, 80, 0.16))
    };

    public static void Play(SoundCue cue)
    {
        _ = PlayAsync(cue);
    }

    public static Task PlayAsync(SoundCue cue, int drainDelayMs = 0)
    {
        if (cue == SoundCue.None || !CueBuffers.TryGetValue(cue, out byte[]? wavBytes))
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            lock (PlaybackLock)
            {
                try
                {
                    using var stream = new MemoryStream(wavBytes, writable: false);
                    using var player = new SoundPlayer(stream);
                    player.PlaySync();
                    if (drainDelayMs > 0)
                    {
                        Thread.Sleep(drainDelayMs);
                    }
                }
                catch
                {
                    // Ignorar si no hay dispositivo de audio disponible.
                }
            }
        });
    }

    private static byte[] BuildSequence(params (double FrequencyHz, int DurationMs, double Amplitude)[] segments)
    {
        int totalSamples = 0;
        foreach ((_, int durationMs, _) in segments)
        {
            totalSamples += (int)(SampleRate * (durationMs / 1000.0));
        }

        int dataSize = totalSamples * sizeof(short);
        using var ms = new MemoryStream(44 + dataSize);
        using var writer = new BinaryWriter(ms);

        // Encabezado RIFF / WAVE PCM 16-bit mono
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // Mono
        writer.Write(SampleRate);
        writer.Write(SampleRate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataSize);

        foreach ((double freq, int durationMs, double amplitude) in segments)
        {
            int count = (int)(SampleRate * (durationMs / 1000.0));
            if (count <= 0) continue;

            int fadeSamples = Math.Min(count / 3, (int)(SampleRate * 0.012));

            for (int i = 0; i < count; i++)
            {
                if (freq <= 0 || amplitude <= 0)
                {
                    writer.Write((short)0);
                    continue;
                }

                double env = 1.0;
                if (fadeSamples > 0)
                {
                    if (i < fadeSamples)
                    {
                        double t = (double)i / fadeSamples;
                        env = 0.5 - 0.5 * Math.Cos(Math.PI * t);
                    }
                    else if (i >= count - fadeSamples)
                    {
                        double t = (double)(count - 1 - i) / fadeSamples;
                        env = 0.5 - 0.5 * Math.Cos(Math.PI * t);
                    }
                }

                double sample = Math.Sin(2.0 * Math.PI * freq * i / SampleRate) * amplitude * env;
                short pcm = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
                writer.Write(pcm);
            }
        }

        writer.Flush();
        return ms.ToArray();
    }
}
