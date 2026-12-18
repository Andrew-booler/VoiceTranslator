using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace VoiceTranslator.Core.Providers.Aliyun;

/// <summary>
/// 阿里云百炼 Fun-ASR realtime（D-12 主选）。
/// 连接在段间复用，每个识别任务换新 task_id（D-16）；任务失败时服务端关闭连接，客户端随即重连。
/// 两种用法：
/// - 逐段识别（<see cref="ISpeechRecognizer"/>）：本地切好段再建任务，<see cref="IRecognitionSession.FinishAsync"/> 一次性取整段文本；
/// - 提前送翻（<see cref="IStreamingSpeechRecognizer"/>）：持续送音频，由服务端 <c>max_sentence_silence</c> 断句，
///   逐句产出送翻单元（见 docs/翻译流水线设计.md「提前送翻」）。
/// </summary>
public sealed class AliyunSpeechRecognizer : ISpeechRecognizer, IStreamingSpeechRecognizer
{
    public const string DefaultModel = "fun-asr-realtime";

    public static Uri DefaultEndpoint { get; } = new("wss://dashscope.aliyuncs.com/api-ws/v1/inference");

    private readonly AliyunWebSocketConnection _connection;
    private readonly string _model;
    private readonly int? _maxSentenceSilenceMs;
    private bool _sessionActive;

    /// <param name="apiKey">百炼 API Key。</param>
    /// <param name="model">识别模型。</param>
    /// <param name="endpoint">端点覆盖。</param>
    /// <param name="maxSentenceSilenceMs">
    /// 提前送翻用的服务端断句静音阈值（200–6000ms）；null 表示使用服务端默认 1300ms。
    /// 只影响 <see cref="StartStreamingSessionAsync"/>，逐段识别不受影响。
    /// </param>
    public AliyunSpeechRecognizer(
        string apiKey,
        string model = DefaultModel,
        Uri? endpoint = null,
        int? maxSentenceSilenceMs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _connection = new AliyunWebSocketConnection(endpoint ?? DefaultEndpoint, apiKey);
        _model = model;
        _maxSentenceSilenceMs = maxSentenceSilenceMs;
    }

    public async Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken)
    {
        var taskId = await StartTaskAsync(cancellationToken, streaming: false);
        return new RecognitionSession(this, taskId);
    }

    public async Task<IStreamingRecognitionSession> StartStreamingSessionAsync(CancellationToken cancellationToken)
    {
        var taskId = await StartTaskAsync(cancellationToken, streaming: true);
        return new StreamingRecognitionSession(this, taskId);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    /// <summary>成功建连次数：段间复用成立时，多段识别后仍为 1（D-16 / Q-11）。</summary>
    public int ConnectionCount => _connection.ConnectCount;

    /// <summary>发送 run-task 并返回本次任务的 task_id；失败时释放会话占用并丢弃连接。</summary>
    private async Task<string> StartTaskAsync(CancellationToken cancellationToken, bool streaming)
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

            var parameters = new Dictionary<string, object>
            {
                ["sample_rate"] = 16000,
                ["format"] = "pcm",
            };

            if (streaming && _maxSentenceSilenceMs is { } silence)
            {
                // 提前送翻的断句口径统一到服务端：这个阈值就是「送翻信号」的产生条件。
                parameters["max_sentence_silence"] = silence;
            }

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
                        parameters,
                        input = new { },
                    },
                },
                cancellationToken);

            return taskId;
        }
        catch
        {
            _sessionActive = false;
            _connection.Reset();
            throw;
        }
    }

    private void ReleaseSession() => _sessionActive = false;

    private async Task FinishTaskAsync(string taskId, CancellationToken cancellationToken) =>
        await _connection.SendJsonAsync(
            new
            {
                header = new { action = "finish-task", task_id = taskId, streaming = "duplex" },
                payload = new { input = new { } },
            },
            cancellationToken);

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
                await _owner.FinishTaskAsync(_taskId, cancellationToken);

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
                            if (TryReadSentence(root, out var sentenceId, out var text, out _))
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
    }

    /// <summary>
    /// 提前送翻会话：后台持续收包，把每个 <c>sentence_end</c> 变成一个送翻单元；
    /// <see cref="FinishAsync"/> 只返回「尚未作为单元产出」的尾段文本，避免同一句重复送翻。
    /// </summary>
    private sealed class StreamingRecognitionSession : IStreamingRecognitionSession
    {
        private readonly AliyunSpeechRecognizer _owner;
        private readonly string _taskId;
        private readonly Channel<RecognitionUnit> _units = Channel.CreateUnbounded<RecognitionUnit>();
        private readonly CancellationTokenSource _abort = new();
        private readonly object _sync = new();
        private readonly List<(int Id, string Text)> _sentences = [];
        private readonly HashSet<int> _ended = [];
        private readonly Task _receiver;

        private string _tailText = string.Empty;
        private bool _tailComputed;
        private bool _finished;
        private bool _completed;
        private Exception? _failure;

        public StreamingRecognitionSession(AliyunSpeechRecognizer owner, string taskId)
        {
            _owner = owner;
            _taskId = taskId;
            _receiver = Task.Run(ReceiveLoopAsync);
        }

        public Exception? Failure => _failure;

        public async ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
        {
            if (_finished)
            {
                throw new InvalidOperationException("识别任务已结束，不能再送入音频。");
            }

            await _owner._connection.SendBinaryAsync(pcm, cancellationToken);
        }

        public async Task<RecognitionUnit?> WaitForUnitAsync(CancellationToken cancellationToken)
        {
            while (await _units.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_units.Reader.TryRead(out var unit))
                {
                    return unit;
                }
            }

            return null;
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
                if (!_completed && _failure is null)
                {
                    await _owner.FinishTaskAsync(_taskId, cancellationToken);
                }

                await _receiver.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (_failure is { } failure)
                {
                    throw failure is ProviderException provider ? provider : new ProviderException("ASR", failure.Message);
                }

                return TakeTailText();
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
                // 未正常终结：服务端仍有未结束任务，连接不再可信（D-16）。
                _owner._connection.Reset();
            }

            _abort.Cancel();
            _owner.ReleaseSession();
            return ValueTask.CompletedTask;
        }
        private async Task ReceiveLoopAsync()
        {
            try
            {
                while (true)
                {
                    var (kind, payload) = await _owner._connection.ReceiveAsync(_abort.Token);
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
                            HandleResult(root);
                            break;

                        case "task-finished":
                            _completed = true;
                            return;

                        case "task-failed":
                            // 失败任务会关闭连接（D-16），交给调用方丢弃该会话。
                            _owner._connection.Reset();
                            _failure = new ProviderException("ASR", $"识别任务失败：{aliyunEvent.Error}");
                            return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Dispose 主动中止收包：不算任务失败。
            }
            catch (Exception ex)
            {
                _failure ??= ex;
            }
            finally
            {
                ComputeTailText();
                _units.Writer.TryComplete();
            }
        }

        private void HandleResult(JsonElement root)
        {
            if (!TryReadSentence(root, out var sentenceId, out var text, out var sentenceEnd))
            {
                return;
            }

            RecognitionUnit? unit = null;
            lock (_sync)
            {
                if (text.Length > 0)
                {
                    ApplySentence(sentenceId, text);
                }

                if (sentenceEnd && _ended.Add(sentenceId))
                {
                    var index = _sentences.FindIndex(sentence => sentence.Id == sentenceId);
                    var final = index >= 0 ? _sentences[index].Text : string.Empty;
                    if (!string.IsNullOrWhiteSpace(final))
                    {
                        unit = new RecognitionUnit(final, sentenceId);
                    }
                }
            }

            if (unit is not null)
            {
                _units.Writer.TryWrite(unit);
            }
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

        /// <summary>尾段 = 没有收到 <c>sentence_end</c> 的那些句子的最新文本（通常只有一句）。</summary>
        private void ComputeTailText()
        {
            lock (_sync)
            {
                if (_tailComputed)
                {
                    return;
                }

                _tailComputed = true;
                foreach (var (id, text) in _sentences)
                {
                    if (!_ended.Contains(id) && text.Length > 0)
                    {
                        _tailText += text;
                    }
                }
            }
        }

        private string TakeTailText()
        {
            ComputeTailText();
            lock (_sync)
            {
                return _tailText.Trim();
            }
        }
    }

    private static bool TryReadSentence(
        JsonElement root,
        out int sentenceId,
        out string text,
        out bool sentenceEnd)
    {
        sentenceId = 0;
        text = string.Empty;
        sentenceEnd = false;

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

        if (sentence.TryGetProperty("sentence_end", out var endElement) && endElement.ValueKind == JsonValueKind.True)
        {
            sentenceEnd = true;
        }

        if (sentence.TryGetProperty("text", out var textElement) && textElement.GetString() is { } value)
        {
            text = value;
        }

        return true;
    }
}
