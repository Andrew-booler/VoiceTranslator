using System.Net;
using System.Net.Sockets;
using VoiceTranslator.Core.Presentation;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Core.Tests;

public sealed class ProviderErrorTextTests
{
    [Theory]
    [InlineData("[MT] HTTP 429：quota exceeded", "限流")]
    [InlineData("[ASR] HTTP 401：invalid api key", "鉴权失败")]
    [InlineData("[TTS] HTTP 503：service unavailable", "服务异常")]
    [InlineData("[MT] 请求超时（1500ms）", "超时")]
    [InlineData("[ASR] WebSocket 连接已断开", "网络")]
    public void Provider_Message_Is_Mapped_To_Readable_Text(string message, string expected)
    {
        var text = ProviderErrorText.Describe(new ProviderException("test", message));

        Assert.Contains(expected, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Http_Status_Is_Mapped()
    {
        var exception = new HttpRequestException("boom", null, HttpStatusCode.TooManyRequests);
        Assert.Contains("限流", ProviderErrorText.Describe(exception), StringComparison.Ordinal);

        var auth = new HttpRequestException("boom", null, HttpStatusCode.Unauthorized);
        Assert.Contains("鉴权失败", ProviderErrorText.Describe(auth), StringComparison.Ordinal);
    }

    [Fact]
    public void Network_And_Timeout_Exceptions_Are_Readable()
    {
        Assert.Contains("网络", ProviderErrorText.Describe(new SocketException(10054)), StringComparison.Ordinal);
        Assert.Contains("超时", ProviderErrorText.Describe(new TimeoutException()), StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_Provider_Message_Keeps_Original_Text()
    {
        var text = ProviderErrorText.Describe(new ProviderException("MT", "响应缺少 choices[0].message.content。"));

        Assert.Contains("choices[0].message.content", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Detail_Unrecognized_Is_Returned_As_Is()
    {
        Assert.Equal("合成未返回任何音频帧（FR-401）。", ProviderErrorText.DescribeDetail("合成未返回任何音频帧（FR-401）。"));
        Assert.Contains("限流", ProviderErrorText.DescribeDetail("HTTP 429：quota"), StringComparison.Ordinal);
        Assert.Null(ProviderErrorText.DescribeDetail(null));
    }
}
