using System.Buffers.Binary;
using System.Text;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>一段 16kHz / 单声道 / 16bit PCM 及其时长。</summary>
internal sealed record PcmAudio(byte[] Pcm, TimeSpan Duration);

/// <summary>
/// 读取 WAV 文件并校验为 Core 统一格式（D-09）。其他采样率/声道/位深直接拒绝，不做隐式重采样。
/// </summary>
internal static class WavPcmReader
{
    public static PcmAudio Read(string path) => Parse(File.ReadAllBytes(path), path);

    public static PcmAudio Parse(byte[] wav, string sourceName)
    {
        if (wav.Length < 44
            || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF"
            || Encoding.ASCII.GetString(wav, 8, 4) != "WAVE")
        {
            throw new NotSupportedException($"{sourceName} 不是 RIFF/WAVE 文件。");
        }

        int format = 0, channels = 0, sampleRate = 0, bitsPerSample = 0;
        byte[]? pcm = null;

        var offset = 12;
        while (offset + 8 <= wav.Length)
        {
            var id = Encoding.ASCII.GetString(wav, offset, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(offset + 4));
            var body = offset + 8;
            if (size < 0 || body + size > wav.Length)
            {
                break;
            }

            if (id == "fmt " && size >= 16)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body + 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(body + 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body + 14));
            }
            else if (id == "data")
            {
                pcm = wav[body..(body + size)];
            }

            offset = body + size + (size % 2);
        }

        if (pcm is null || channels == 0)
        {
            throw new NotSupportedException($"{sourceName} 缺少 fmt 或 data 块。");
        }

        if (format != 1 || channels != 1 || sampleRate != PcmFormat.Speech16kMono.SampleRate || bitsPerSample != 16)
        {
            throw new NotSupportedException(
                $"{sourceName} 为 {sampleRate}Hz/{channels}ch/{bitsPerSample}bit/format={format}，只支持 16000Hz/1ch/16bit PCM。");
        }

        var usable = pcm.Length - (pcm.Length % 2); // 丢掉可能残留的半个采样
        var trimmed = pcm[..usable];
        return new PcmAudio(trimmed, TimeSpan.FromSeconds(usable / (double)PcmFormat.Speech16kMono.BytesPerSecond));
    }
}
