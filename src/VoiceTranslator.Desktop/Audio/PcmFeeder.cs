using System.Runtime.CompilerServices;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>
/// 把整段 PCM 按 1:1 实时速率送入管线（M1 只有文件输入，用它模拟采集节奏）。
/// 用 <see cref="PeriodicTimer"/> 按绝对节拍推进：<c>Task.Delay</c> 会按帧累积定时器粒度
/// （实测每 100ms 帧约慢 15ms，80 帧累计可达 1s 以上），把识别耗时虚增到「源语音结束」之外。
/// 末尾补 300ms 静音模拟切句门限，促使服务端自然终结；这段静音发生在 PcmEnd 之后，会计入识别耗时。
/// </summary>
internal static class PcmFeeder
{
    private const int FrameMilliseconds = 100;
    private const int TrailingSilenceMilliseconds = 300;

    public static async IAsyncEnumerable<ReadOnlyMemory<byte>> FeedAsync(
        byte[] pcm,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var frameBytes = PcmFormat.Speech16kMono.BytesPerSecond * FrameMilliseconds / 1000;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(FrameMilliseconds));

        for (var offset = 0; offset < pcm.Length; offset += frameBytes)
        {
            yield return pcm.AsMemory(offset, Math.Min(frameBytes, pcm.Length - offset));
            await timer.WaitForNextTickAsync(cancellationToken);
        }

        var silence = new byte[frameBytes];
        for (var sent = 0; sent < TrailingSilenceMilliseconds; sent += FrameMilliseconds)
        {
            yield return silence;
            await timer.WaitForNextTickAsync(cancellationToken);
        }
    }
}
