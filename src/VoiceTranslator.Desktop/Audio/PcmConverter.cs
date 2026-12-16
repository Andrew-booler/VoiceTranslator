using System.Buffers.Binary;
using NAudio.Wave;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>
/// 把 Core 的 16kHz / 单声道 / 16bit PCM 转成设备混音格式：线性插值重采样 + 声道复制。
/// 重采样只允许出现在 Desktop 音频后端（D-09）。
/// </summary>
internal static class PcmConverter
{
    public static byte[] ToDeviceFormat(ReadOnlySpan<byte> source, WaveFormat target, double gain = 1.0)
    {
        var inputSamples = source.Length / 2;
        if (inputSamples == 0)
        {
            return [];
        }

        var clampedGain = double.IsNaN(gain) ? 1.0 : Math.Clamp(gain, 0, 1);
        var bytesPerSample = target.BitsPerSample / 8;
        var outputSamples = (int)Math.Round((double)inputSamples * target.SampleRate / PcmFormat.Speech16kMono.SampleRate);
        var buffer = new byte[outputSamples * target.Channels * bytesPerSample];
        var isFloat = target.Encoding == WaveFormatEncoding.IeeeFloat
                      || (target.Encoding == WaveFormatEncoding.Extensible && target.BitsPerSample == 32);

        for (var index = 0; index < outputSamples; index++)
        {
            var position = (double)index * PcmFormat.Speech16kMono.SampleRate / target.SampleRate;
            var left = (int)position;
            var fraction = position - left;
            var first = ReadSample(source, left, inputSamples);
            var second = ReadSample(source, left + 1, inputSamples);
            var sample = (float)((first + (second - first) * fraction) * clampedGain);

            for (var channel = 0; channel < target.Channels; channel++)
            {
                var offset = (index * target.Channels + channel) * bytesPerSample;
                if (isFloat)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(offset), sample);
                }
                else if (target.BitsPerSample == 16)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset), (short)(sample * short.MaxValue));
                }
                else
                {
                    throw new NotSupportedException($"不支持的设备混音格式：{target}");
                }
            }
        }

        return buffer;
    }

    private static float ReadSample(ReadOnlySpan<byte> source, int index, int count)
    {
        var clamped = Math.Clamp(index, 0, count - 1);
        return BinaryPrimitives.ReadInt16LittleEndian(source.Slice(clamped * 2, 2)) / 32768f;
    }
}
