using System.Collections.Concurrent;
using System.IO;
using System.Media;
using MaiTape.Core.Config;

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
    private static readonly ConcurrentDictionary<(SoundPack Pack, SoundCue Cue), byte[]> BufferCache = new();

    private readonly record struct ToneSegment(double FrequencyHz, int DurationMs, double Amplitude);

    private readonly record struct SoundProfileSpec(
        double Harmonic2,
        double Harmonic3,
        double FadeSeconds,
        double DecayRate);

    public static void Play(SoundCue cue, SoundPack pack = SoundPack.Classic)
    {
        _ = PlayAsync(cue, pack);
    }

    public static Task PlayAsync(SoundCue cue, SoundPack pack = SoundPack.Classic, int drainDelayMs = 0)
    {
        if (cue == SoundCue.None)
        {
            return Task.CompletedTask;
        }

        if (!Enum.IsDefined(pack))
        {
            pack = SoundPack.Classic;
        }

        byte[]? wavBytes = BufferCache.GetOrAdd((pack, cue), static key => SynthesizeCue(key.Pack, key.Cue));
        if (wavBytes is null || wavBytes.Length == 0)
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

    private static byte[] SynthesizeCue(SoundPack pack, SoundCue cue)
    {
        SoundProfileSpec spec = pack switch
        {
            SoundPack.Soft => new SoundProfileSpec(Harmonic2: 0.12, Harmonic3: 0.0, FadeSeconds: 0.018, DecayRate: 2.2),
            SoundPack.Minimal => new SoundProfileSpec(Harmonic2: 0.0, Harmonic3: 0.0, FadeSeconds: 0.006, DecayRate: 0.0),
            SoundPack.Crystal => new SoundProfileSpec(Harmonic2: 0.18, Harmonic3: 0.06, FadeSeconds: 0.008, DecayRate: 4.0),
            _ => new SoundProfileSpec(Harmonic2: 0.0, Harmonic3: 0.0, FadeSeconds: 0.012, DecayRate: 0.0)
        };

        ToneSegment[] segments = (pack, cue) switch
        {
            // Clásico (idéntico a v1.0.0)
            (SoundPack.Classic, SoundCue.StartRecording) => [new(587.33, 65, 0.20), new(0, 14, 0), new(880.00, 90, 0.20)],
            (SoundPack.Classic, SoundCue.StopRecording) => [new(783.99, 60, 0.18), new(0, 14, 0), new(523.25, 95, 0.18)],
            (SoundPack.Classic, SoundCue.ClipSaved) => [new(659.25, 55, 0.18), new(0, 12, 0), new(880.00, 55, 0.19), new(0, 12, 0), new(1174.66, 100, 0.20)],
            (SoundPack.Classic, SoundCue.ToggleOn) => [new(659.25, 65, 0.15)],
            (SoundPack.Classic, SoundCue.ToggleOff) => [new(493.88, 65, 0.15)],
            (SoundPack.Classic, SoundCue.Error) => [new(329.63, 60, 0.16), new(0, 18, 0), new(261.63, 80, 0.16)],

            // Suave (timbre cálido más grave)
            (SoundPack.Soft, SoundCue.StartRecording) => [new(261.63, 80, 0.16), new(0, 14, 0), new(392.00, 115, 0.17)],
            (SoundPack.Soft, SoundCue.StopRecording) => [new(392.00, 75, 0.16), new(0, 14, 0), new(261.63, 120, 0.16)],
            (SoundPack.Soft, SoundCue.ClipSaved) => [new(261.63, 65, 0.15), new(0, 12, 0), new(329.63, 65, 0.16), new(0, 12, 0), new(392.00, 125, 0.17)],
            (SoundPack.Soft, SoundCue.ToggleOn) => [new(329.63, 80, 0.14)],
            (SoundPack.Soft, SoundCue.ToggleOff) => [new(261.63, 80, 0.14)],
            (SoundPack.Soft, SoundCue.Error) => [new(220.00, 75, 0.15), new(0, 18, 0), new(174.61, 110, 0.15)],

            // Minimal (pulsos breves y discretos)
            (SoundPack.Minimal, SoundCue.StartRecording) => [new(740.00, 32, 0.14), new(0, 16, 0), new(987.77, 40, 0.15)],
            (SoundPack.Minimal, SoundCue.StopRecording) => [new(880.00, 32, 0.14), new(0, 16, 0), new(622.25, 42, 0.14)],
            (SoundPack.Minimal, SoundCue.ClipSaved) => [new(987.77, 30, 0.14), new(0, 14, 0), new(1318.51, 48, 0.15)],
            (SoundPack.Minimal, SoundCue.ToggleOn) => [new(880.00, 30, 0.13)],
            (SoundPack.Minimal, SoundCue.ToggleOff) => [new(587.33, 30, 0.13)],
            (SoundPack.Minimal, SoundCue.Error) => [new(349.23, 40, 0.14), new(0, 18, 0), new(293.66, 48, 0.14)],

            // Cristal (timbre agudo tipo campana ligera)
            (SoundPack.Crystal, SoundCue.StartRecording) => [new(1046.50, 55, 0.14), new(0, 10, 0), new(1567.98, 110, 0.15)],
            (SoundPack.Crystal, SoundCue.StopRecording) => [new(1318.51, 55, 0.14), new(0, 10, 0), new(880.00, 115, 0.14)],
            (SoundPack.Crystal, SoundCue.ClipSaved) => [new(1046.50, 48, 0.14), new(0, 10, 0), new(1318.51, 48, 0.15), new(0, 10, 0), new(2093.00, 130, 0.15)],
            (SoundPack.Crystal, SoundCue.ToggleOn) => [new(1318.51, 75, 0.13)],
            (SoundPack.Crystal, SoundCue.ToggleOff) => [new(987.77, 75, 0.13)],
            (SoundPack.Crystal, SoundCue.Error) => [new(523.25, 55, 0.14), new(0, 16, 0), new(392.00, 95, 0.14)],

            _ => []
        };

        return BuildSequence(spec, segments);
    }

    private static byte[] BuildSequence(SoundProfileSpec spec, params ToneSegment[] segments)
    {
        if (segments.Length == 0)
        {
            return [];
        }

        int totalSamples = 0;
        foreach (ToneSegment seg in segments)
        {
            totalSamples += (int)(SampleRate * (seg.DurationMs / 1000.0));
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

        double harmonicNorm = 1.0 + spec.Harmonic2 + spec.Harmonic3;

        foreach (ToneSegment seg in segments)
        {
            int count = (int)(SampleRate * (seg.DurationMs / 1000.0));
            if (count <= 0) continue;

            int fadeSamples = Math.Min(count / 3, (int)(SampleRate * spec.FadeSeconds));

            for (int i = 0; i < count; i++)
            {
                if (seg.FrequencyHz <= 0 || seg.Amplitude <= 0)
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

                if (spec.DecayRate > 0.0)
                {
                    double progress = (double)i / count;
                    env *= Math.Exp(-spec.DecayRate * progress);
                }

                double phase = 2.0 * Math.PI * seg.FrequencyHz * i / SampleRate;
                double wave = Math.Sin(phase);
                if (spec.Harmonic2 > 0.0)
                {
                    wave += spec.Harmonic2 * Math.Sin(2.0 * phase);
                }

                if (spec.Harmonic3 > 0.0)
                {
                    wave += spec.Harmonic3 * Math.Sin(3.0 * phase);
                }

                double sample = (wave / harmonicNorm) * seg.Amplitude * env;
                short pcm = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
                writer.Write(pcm);
            }
        }

        writer.Flush();
        return ms.ToArray();
    }
}
