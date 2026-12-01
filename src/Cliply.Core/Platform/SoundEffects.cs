using System.Runtime.InteropServices;
using Cliply.Core.Interop;

namespace Cliply.Core.Platform;

/// <summary>Generated sounds (no audio files needed), played asynchronously via winmm.</summary>
public static unsafe class SoundEffects
{
    private static GCHandle _playing;
    private static readonly object Lock = new();
    private static byte[]? _saveSound;
    private static byte[]? _errorSound;

    /// <summary>Short, pleasant two-note confirmation (≈150 ms).</summary>
    public static void PlaySaved() => Play(_saveSound ??= Concat(
        Tone(0.055, 1046.5, 0.22), Tone(0.09, 1568.0, 0.20)));

    public static void PlayError() => Play(_errorSound ??= Concat(Tone(0.09, 392.0, 0.22), Tone(0.12, 311.1, 0.2)));

    public static void Play(byte[] wav)
    {
        lock (Lock)
        {
            Native.PlaySoundNull(IntPtr.Zero, IntPtr.Zero, Native.SND_PURGE);
            if (_playing.IsAllocated) _playing.Free();
            _playing = GCHandle.Alloc(wav, GCHandleType.Pinned);
            Native.PlaySoundW((byte*)_playing.AddrOfPinnedObject(), IntPtr.Zero, Native.SND_MEMORY | Native.SND_ASYNC | Native.SND_NODEFAULT);
        }
    }

    /// <summary>16-bit mono PCM tone with short fade in/out.</summary>
    public static short[] Tone(double seconds, double frequency, double amplitude, int sampleRate = 48000)
    {
        int n = (int)(seconds * sampleRate);
        int fade = Math.Min(n / 4, sampleRate / 200);
        var s = new short[n];
        for (int i = 0; i < n; i++)
        {
            double env = Math.Min(1.0, Math.Min(i, n - 1 - i) / (double)Math.Max(1, fade));
            s[i] = (short)(Math.Sin(2 * Math.PI * frequency * i / sampleRate) * amplitude * env * short.MaxValue);
        }
        return s;
    }

    public static byte[] Concat(params short[][] parts) => ToWav(parts.SelectMany(p => p).ToArray());

    public static byte[] ToWav(short[] samples, int sampleRate = 48000)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int dataBytes = samples.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(sampleRate); w.Write(sampleRate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(dataBytes);
        foreach (var x in samples) w.Write(x);
        return ms.ToArray();
    }
}
