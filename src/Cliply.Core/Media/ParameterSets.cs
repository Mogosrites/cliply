using FFmpeg.AutoGen;

namespace Cliply.Core.Media;

/// <summary>
/// Extracts H.264 SPS/PPS or HEVC VPS/SPS/PPS from an Annex-B keyframe. Used when an
/// encoder (e.g. Media Foundation) provides no global header, so every clip – which can
/// start at any keyframe – still gets a valid MP4 decoder configuration.
/// </summary>
public static unsafe class ParameterSets
{
    public static byte[]? Extract(byte* data, int size, AVCodecID codec)
    {
        var result = new List<byte>(256);
        int pos = 0;
        while (TryFindStartCode(data, size, pos, out int nalStart))
        {
            int next = nalStart;
            int nalEnd = size;
            if (TryFindStartCode(data, size, nalStart, out int following))
            {
                // following points behind the next start code; step back over it (3 or 4 bytes)
                nalEnd = following - 3;
                if (nalEnd > nalStart && data[nalEnd - 1] == 0) nalEnd--;
                next = following - 3;
            }
            else next = size;

            if (nalEnd > nalStart)
            {
                byte header = data[nalStart];
                bool isParameterSet = codec == AVCodecID.AV_CODEC_ID_HEVC
                    ? ((header >> 1) & 0x3F) is 32 or 33 or 34
                    : (header & 0x1F) is 7 or 8;
                if (isParameterSet)
                {
                    result.AddRange(new byte[] { 0, 0, 0, 1 });
                    for (int i = nalStart; i < nalEnd; i++) result.Add(data[i]);
                }
            }
            pos = next;
            if (pos >= size) break;
        }
        return result.Count > 0 ? result.ToArray() : null;
    }

    /// <summary>Finds the next 00 00 01 start code at or after <paramref name="from"/>; returns the index after it.</summary>
    private static bool TryFindStartCode(byte* data, int size, int from, out int afterStartCode)
    {
        for (int i = from; i + 2 < size; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                afterStartCode = i + 3;
                return true;
            }
        }
        afterStartCode = -1;
        return false;
    }
}
