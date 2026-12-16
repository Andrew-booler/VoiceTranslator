using System.Net.WebSockets;

namespace VoiceTranslator.Core.Providers.Aliyun;

/// <summary>
/// 百炼双向流式 WebSocket 连接（ASR 与 TTS 共用同一端点与鉴权方式）。
/// 连接在任务之间复用（D-16）；任务失败时服务端会关闭连接，必须调用 <see cref="Reset"/> 后重连。
/// </summary>
internal sealed class AliyunWebSocketConnection : IAsyncDisposable
{
    private readonly Uri _endpoint;
    private readonly string _apiKey;
    private ClientWebSocket? _socket;

    public AliyunWebSocketConnection(Uri endpoint, string apiKey)
    {
        _endpoint = endpoint;
        _apiKey = apiKey;
    }

    /// <summary>成功建连次数，用于验证「段间复用同一连接」（D-16 / Q-11）。</summary>
    public int ConnectCount { get; private set; }

    /// <summary>连接已建立且处于 Open 状态时直接复用，否则重新建连。</summary>
    public async Task ConnectIfNeededAsync(CancellationToken cancellationToken)
    {
        if (_socket is { State: WebSocketState.Open })
        {
            return;
        }

        Reset();

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {_apiKey}");
        await socket.ConnectAsync(_endpoint, cancellationToken);
        _socket = socket;
        ConnectCount++;
    }

    private ClientWebSocket Socket =>
        _socket is { State: WebSocketState.Open }
            ? _socket
            : throw new InvalidOperationException("WebSocket 连接尚未建立或已关闭。");

    public async Task SendJsonAsync(object message, CancellationToken cancellationToken)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(message));
        await Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }

    public Task SendBinaryAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken) =>
        Socket.SendAsync(pcm, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken).AsTask();

    /// <summary>读取一整条消息；分片会被拼接为一条返回。</summary>
    public async Task<(WebSocketMessageType Kind, byte[] Payload)> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await Socket.ReceiveAsync(buffer, cancellationToken);
            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return (result.MessageType, stream.ToArray());
            }
        }
    }

    /// <summary>断开并丢弃当前连接；下次使用会重新建连。</summary>
    public void Reset()
    {
        _socket?.Dispose();
        _socket = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_socket is { State: WebSocketState.Open or WebSocketState.CloseReceived })
        {
            try
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, statusDescription: null, CancellationToken.None);
            }
            catch (Exception)
            {
                // 关闭阶段的异常不影响后续流程：连接随即被丢弃。
            }
        }

        Reset();
    }
}
