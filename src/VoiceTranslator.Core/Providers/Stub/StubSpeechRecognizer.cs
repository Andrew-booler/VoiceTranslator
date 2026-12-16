namespace VoiceTranslator.Core.Providers.Stub;

/// <summary>
/// 识别替身（NFR-09）：不建连、不联网，按配置返回文本，可注入延迟与失败。
/// 空文本用于覆盖 FR-206 的空结果路径，延迟配合取消令牌用于覆盖超时路径。
/// </summary>
public sealed class StubSpeechRecognizer : ISpeechRecognizer
{
    private readonly string _text;

    public StubSpeechRecognizer(string text) => _text = text;

    /// <summary>FinishAsync 的模拟耗时；配合取消令牌可复现「终结超时」。</summary>
    public TimeSpan FinishDelay { get; init; } = TimeSpan.Zero;

    public bool FailOnFinish { get; init; }

    public int SessionCount { get; private set; }

    public long ReceivedBytes { get; private set; }

    public Task<IRecognitionSession> StartSessionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SessionCount++;
        return Task.FromResult<IRecognitionSession>(new Session(this));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Session : IRecognitionSession
    {
        private readonly StubSpeechRecognizer _owner;

        public Session(StubSpeechRecognizer owner) => _owner = owner;

        public ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _owner.ReceivedBytes += pcm.Length;
            return ValueTask.CompletedTask;
        }

        public async Task<string> FinishAsync(CancellationToken cancellationToken)
        {
            if (_owner.FinishDelay > TimeSpan.Zero)
            {
                await Task.Delay(_owner.FinishDelay, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (_owner.FailOnFinish)
            {
                throw new ProviderException("ASR", "替身注入的识别失败。");
            }

            return _owner._text;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
