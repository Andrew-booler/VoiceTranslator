using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Core.Tests;

public class PcmFormatTests
{
    [Fact]
    public void Speech16kMono_Is_16000Hz_1ch_16bit()
    {
        var format = PcmFormat.Speech16kMono;

        Assert.Equal(16000, format.SampleRate);
        Assert.Equal(1, format.Channels);
        Assert.Equal(16, format.BitsPerSample);
    }

    [Fact]
    public void BytesPerSecond_For_16k_Mono_16bit_Is_32000()
    {
        Assert.Equal(32000, PcmFormat.Speech16kMono.BytesPerSecond);
    }

    [Theory]
    [InlineData(0, 1, 16)]
    [InlineData(-1, 1, 16)]
    [InlineData(16000, 0, 16)]
    [InlineData(16000, 9, 16)]
    [InlineData(16000, 1, 12)]
    public void Validate_Rejects_Out_Of_Range_Values(int sampleRate, int channels, int bitsPerSample)
    {
        var format = new PcmFormat(sampleRate, channels, bitsPerSample);

        Assert.Throws<ArgumentOutOfRangeException>(format.Validate);
    }
}
