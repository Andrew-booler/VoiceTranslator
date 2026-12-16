using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Core.Tests;

public sealed class PcmRingBufferTests
{
    private static byte[] Bytes(params byte[] values) => values;

    [Theory]
    [InlineData(0)]
    [InlineData(-32000)]
    public void Constructor_Rejects_Non_Positive_Capacity(int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PcmRingBuffer(capacity));
    }

    [Fact]
    public void Write_Then_Read_Roundtrips_Data()
    {
        var buffer = new PcmRingBuffer(8);

        buffer.Write(Bytes(1, 2, 3, 4));

        Assert.Equal(4, buffer.AvailableBytes);
        Assert.Equal(4, buffer.TotalWrittenBytes);
        Assert.Equal(0, buffer.DroppedBytes);

        var destination = new byte[8];
        Assert.Equal(4, buffer.Read(destination));
        Assert.Equal(Bytes(1, 2, 3, 4), destination[..4]);
        Assert.Equal(0, buffer.AvailableBytes);
        Assert.Equal(0, buffer.Read(destination));
    }

    [Fact]
    public void Read_Returns_At_Most_Destination_Length()
    {
        var buffer = new PcmRingBuffer(8);
        buffer.Write(Bytes(1, 2, 3, 4, 5));

        var destination = new byte[2];

        Assert.Equal(2, buffer.Read(destination));
        Assert.Equal(Bytes(1, 2), destination);
        Assert.Equal(3, buffer.AvailableBytes);
    }

    [Fact]
    public void Reads_Wrap_Around_Buffer_End()
    {
        var buffer = new PcmRingBuffer(10);
        buffer.Write(Bytes(0, 1, 2, 3, 4, 5, 6));
        buffer.Read(new byte[5]);
        buffer.Write(Bytes(7, 8, 9, 10, 11, 12));

        var destination = new byte[8];
        Assert.Equal(8, buffer.Read(destination));
        Assert.Equal(Bytes(5, 6, 7, 8, 9, 10, 11, 12), destination);
    }

    [Fact]
    public void Overflow_Drops_Oldest_Bytes_And_Counts_Them()
    {
        var buffer = new PcmRingBuffer(10);
        buffer.Write(Bytes(1, 2, 3, 4));
        buffer.Write(Bytes(5, 6, 7, 8, 9, 10, 11, 12));

        Assert.Equal(10, buffer.AvailableBytes);
        Assert.Equal(12, buffer.TotalWrittenBytes);
        Assert.Equal(2, buffer.DroppedBytes);

        var destination = new byte[10];
        Assert.Equal(10, buffer.Read(destination));
        Assert.Equal(Bytes(3, 4, 5, 6, 7, 8, 9, 10, 11, 12), destination);
    }

    [Fact]
    public void Write_Exactly_Capacity_Replaces_All_Content()
    {
        var buffer = new PcmRingBuffer(4);
        buffer.Write(Bytes(1, 2));
        buffer.Write(Bytes(3, 4, 5, 6));

        Assert.Equal(4, buffer.AvailableBytes);
        Assert.Equal(2, buffer.DroppedBytes);

        var destination = new byte[4];
        Assert.Equal(4, buffer.Read(destination));
        Assert.Equal(Bytes(3, 4, 5, 6), destination);
    }

    [Fact]
    public void Write_Larger_Than_Capacity_Is_Rejected()
    {
        var buffer = new PcmRingBuffer(4);

        Assert.Throws<ArgumentException>(() => buffer.Write(new byte[5]));
    }

    [Fact]
    public void Speech_Format_Capacity_Maps_To_Whole_Seconds()
    {
        const int seconds = 30;
        var buffer = new PcmRingBuffer(seconds * PcmFormat.Speech16kMono.BytesPerSecond);

        // 16kHz / 单声道 / 16bit 每秒 32000 字节，30 秒即 960,000 字节。
        Assert.Equal(960_000, buffer.Capacity);
    }
}
