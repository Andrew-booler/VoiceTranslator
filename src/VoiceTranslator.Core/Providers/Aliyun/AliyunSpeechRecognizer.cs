using System.Net.WebSockets;
using System.Text.Json;

namespace VoiceTranslator.Core.Providers.Aliyun;

/// <summary>
/// 阿里云百炼 Fun-ASR realtime（D-12 主选）。
/// 连接在段间复用，每个识别任务换新 task_id（D-16）；任务失败时服务端关闭连接，客户端随即重连。
/// </summary>
public sealed class AliyunSpeechRecognizer : ISpeechRecognizer
{
    public const string DefaultModel = "fun-asr-realtime";

    public static Uri DefaultEndpoint { get; } = new("wss://dashscope.aliyuncs.com/api-ws/v1/inference");

    private readonly AliyunWebSocketConnection _connection;
    private readonly string _model;
    private bool _sessionActive;

    public AliyunSpeechRecognizer(string apiKey, string model = DefaultModel, Uri? endpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _connection = new AliyunWebSocketConnection(endpoint ?? DefaultEndpoint, apiKey);
        _model = model;
    }

    public async Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken)
    {
        if (_sessionActive)
        {
            throw new InvalidOperationException("同一识别客户端不允许并行开启两个任务：MVP 单会话串行（D-16）。");
        }

        _sessionActive = true;
        var taskId = Guid.NewGuid().ToString("N");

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
                        task = "asr",
                        function = "recognition",
                        model = _model,
                        parameters = new { sample_rate = 16000, format = "pcm" },
                        input = new { },
                    },
                },
                cancellationToken);

            return new RecognitionSession(this, taskId);
        }
        catch
        {
            _sessionActive = false;
            _connection.Reset();
            throw;
        }
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    /// <summary>成功建连次数：段间复用成立时，多段识别后仍为 1（D-16 / Q-11）。</summary>
    public int ConnectionCount => _connection.ConnectCount;

    private void ReleaseSession() => _sessionActive = false;

    private sealed class RecognitionSession : IRecognitionSession
    {
        private readonly AliyunSpeechRecognizer _owner;
        private readonly string _taskId;
        private readonly List<(int Id, string Text)> _sentences = [];
        private bool _finished;
        private bool _completed;

        public RecognitionSession(AliyunSpeechRecognizer owner, string taskId)
        {
            _owner = owner;
            _taskId = taskId;
        }

        public async ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
        {
            if (_finished)
            {
                throw new InvalidOperationException("识别任务已结束，不能再送入音频。");
            }

            await _owner._connection.SendBinaryAsync(pcm, cancellationToken);
        }

        public async Task<string> FinishAsync(CancellationToken cancellationToken)
        {
            if (_finished)
            {
                throw new InvalidOperationException("同一识别任务只能终结一次。");
            }

            _finished = true;

            try
            {
                await _owner._connection.SendJsonAsync(
                    new
                    {
                        header = new { action = "finish-task", task_id = _taskId, streaming = "duplex" },
                        payload = new { input = new { } },
                    },
                    cancellationToken);

                while (true)
                {
                    var (kind, payload) = await _owner._connection.ReceiveAsync(cancellationToken);
                    if (kind != WebSocketMessageType.Text)
                    {
                        continue;
                    }

                    using var document = JsonDocument.Parse(payload);
                    var root = document.RootElement;
                    var aliyunEvent = AliyunEvent.From(root);

                    switch (aliyunEvent.Name)
                    {
                        case "result-generated":
                            if (TryReadSentence(root, out var sentenceId, out var text))
                            {
                                // 服务端每条 result-generated 给的是该句最新完整文本：同一句覆盖，不追加。
                                ApplySentence(sentenceId, text);
                            }

                            break;

                        case "task-finished":
                            _completed = true;
                            return BuildText();

                        case "task-failed":
                            // 失败任务会关闭连接且不可复用（D-16），立即丢弃。
                            _owner._connection.Reset();
                            throw new ProviderException("ASR", $"识别任务失败：{aliyunEvent.Error}");
                    }
                }
            }
            finally
            {
                _owner.ReleaseSession();
            }
        }

        public ValueTask DisposeAsync()
        {
            if (!_completed)
            {
                // 未正常终结（取消、提前释放）时服务端仍有未结束任务，连接不再可信（D-16）。
                _owner._connection.Reset();
            }

            _owner.ReleaseSession();
            return ValueTask.CompletedTask;
        }

        private void ApplySentence(int sentenceId, string text)
        {
            var index = _sentences.FindIndex(sentence => sentence.Id == sentenceId);
            if (index >= 0)
            {
                _sentences[index] = (sentenceId, text);
            }
            else
            {
                _sentences.Add((sentenceId, text));
            }
        }

        /// <summary>按句出现顺序拼接；单段通常只有一句，多句场景（最长段强制切分）也不丢内容。</summary>
        private string BuildText() => string.Concat(_sentences.Select(sentence => sentence.Text)).Trim();

        private static bool TryReadSentence(JsonElement root, out int sentenceId, out string text)
        {
            sentenceId = 0;
            text = string.Empty;

            if (!root.TryGetProperty("payload", out var payload)
                || !payload.TryGetProperty("output", out var output)
                || !output.TryGetProperty("sentence", out var sentence))
            {
                return false;
            }

            if (sentence.TryGetProperty("sentence_id", out var idElement) && idElement.TryGetInt32(out var id))
            {
                sentenceId = id;
            }

            if (!sentence.TryGetProperty("text", out var textElement) || textElement.GetString() is not { } value)
            {
                return false;
            }

            text = value;
            return true;
        }
    }
}
