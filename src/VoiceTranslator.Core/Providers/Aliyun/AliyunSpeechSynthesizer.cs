using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace VoiceTranslator.Core.Providers.Aliyun;

/// <summary>
/// 阿里云百炼 qwen-audio-3.1-tts-flash（D-10 实测可用模型）。
/// 流式返回 16kHz / 单声道 / 16bit PCM；连接在段间复用（模型与供应商 §4.3）。
/// </summary>
public sealed class AliyunSpeechSynthesizer : ISpeechSynthesizer
{
    public const string DefaultModel = "qwen-audio-3.1-tts-flash";

    /// <summary>配置未指定音色时的回退音色（FR-402 音色默认值待 M2 试听后定稿）。</summary>
    public const string DefaultVoice = "longanhuan_v3.1";

    public static Uri DefaultEndpoint { get; } = new("wss://dashscope.aliyuncs.com/api-ws/v1/inference");

    private readonly AliyunWebSocketConnection _connection;
    private readonly string _model;
    private readonly string _voice;
    private readonly double _speed;
    private bool _synthesizing;

    public AliyunSpeechSynthesizer(string apiKey, string model = DefaultModel, string voice = "", double speed = 1.0, Uri? endpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _connection = new AliyunWebSocketConnection(endpoint ?? DefaultEndpoint, apiKey);
        _model = model;
        _voice = voice;
        _speed = speed;
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (_synthesizing)
        {
            throw new InvalidOperationException("同一合成客户端不允许并行合成两段：MVP 单会话串行。");
        }

        _synthesizing = true;
        var taskId = Guid.NewGuid().ToString("N");
        var completed = false;

        try
        {
            await _connection.ConnectIfNeededAsync(cancellationToken);
            await _connection.SendJsonAsync(
                new
                {
                    header = new { action = "run-task", task_id = taskId, streaming = "duplex" },
                    payload = new
                    {
                        task_group = "audio",
                        task = "tts",
                        function = "SpeechSynthesizer",
                        model = _model,
                        parameters = new
                        {
                            text_type = "PlainText",
                            voice = string.IsNullOrWhiteSpace(_voice) ? DefaultVoice : _voice,
                            format = "pcm",
                            sample_rate = 16000,
                            volume = 50,
                            rate = _speed,
                            pitch = 1,
                            enable_ssml = false,
                        },
                        input = new { },
                    },
                },
                cancellationToken);

            while (true)
            {
                var (kind, payload) = await _connection.ReceiveAsync(cancellationToken);
                if (kind == WebSocketMessageType.Binary)
                {
                    // 首帧音频即可送入播放（FR-401），不等整段合成完成。
                    yield return payload;
                    continue;
                }

                using var document = JsonDocument.Parse(payload);
                var aliyunEvent = AliyunEvent.From(document.RootElement);

                switch (aliyunEvent.Name)
                {
                    case "task-started":
                        // 必须等 task-started 后再投递文本，否则服务端拒收。
                        await _connection.SendJsonAsync(
                            new
                            {
                                header = new { action = "continue-task", task_id = taskId, streaming = "duplex" },
                                payload = new { input = new { text } },
                            },
                            cancellationToken);
                        await _connection.SendJsonAsync(
                            new
                            {
                                header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                                payload = new { input = new { } },
                            },
                            cancellationToken);
                        break;

                    case "task-finished":
                        completed = true;
                        yield break;

                    case "task-failed":
                        throw new ProviderException("TTS", $"合成任务失败：{aliyunEvent.Error}");
                }
            }
        }
        finally
        {
            _synthesizing = false;
            if (!completed)
            {
                // 失败或调用方提前停止（FR-404 取消合成）后连接状态不可信，下次重连。
                _connection.Reset();
            }
        }
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    /// <summary>成功建连次数：段间复用成立时，多段合成后仍为 1。</summary>
    public int ConnectionCount => _connection.ConnectCount;
}
