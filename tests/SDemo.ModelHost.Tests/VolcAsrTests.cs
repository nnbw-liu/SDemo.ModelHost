using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SDemo.ModelHost.CloudProviders;

namespace SDemo.ModelHost.Tests;

public sealed class VolcAsrTests
{
    [Fact]
    public void FullClientFrame_HeaderSequenceAndGzipPayload()
    {
        var frame = VolcAsrProtocol.BuildFullClientFrame("""{"audio":{"format":"pcm"}}""");
        Assert.Equal(0x11, frame[0]);
        Assert.Equal(0x11, frame[1]);
        Assert.Equal(0x11, frame[2]);
        Assert.Equal(0, frame[3]);
        Assert.Equal(1, BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4, 4)));
        var size = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(8, 4));
        Assert.Equal(size, (uint)(frame.Length - 12));
        using var gz = new GZipStream(new MemoryStream(frame.AsSpan(12).ToArray()), CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        Assert.Contains("\"format\":\"pcm\"", reader.ReadToEnd());
    }

    [Fact]
    public void AudioFrame_LastUsesNegativeSequence()
    {
        var pcm = new byte[] { 1, 2, 3, 4 };
        var frame = VolcAsrProtocol.BuildAudioFrame(pcm, 5, last: true);
        Assert.Equal(0x11, frame[0]);
        Assert.Equal(0x23, frame[1]);
        Assert.Equal(0x01, frame[2]);
        Assert.Equal(-5, BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4, 4)));
        using var gz = new GZipStream(new MemoryStream(frame.AsSpan(12).ToArray()), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        Assert.Equal(pcm, ms.ToArray());
        Assert.True(VolcAsrProtocol.IsTerminal(new VolcServerFrame("server", -5, 0b0011, "{}", null)));
    }

    [Fact]
    public void Parse_ServerFrame_AndErrorFrame()
    {
        using var ms = new MemoryStream();
        var json = Encoding.UTF8.GetBytes("""{"result":{"text":"你好"}}""");
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(json);
        var payload = ms.ToArray();
        var frame = new byte[12 + payload.Length];
        frame[0] = 0x11;
        frame[1] = (9 << 4) | 1;
        frame[2] = 0x11;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8, 4), (uint)payload.Length);
        payload.CopyTo(frame, 12);
        var parsed = VolcAsrProtocol.Parse(frame);
        Assert.Equal("server", parsed.Kind);
        Assert.Equal(1, parsed.Sequence);
        Assert.Contains("你好", parsed.Json);

        using var err = new MemoryStream();
        err.Write([0x11, 0xF0, 0x00, 0x00]);
        var msg = Encoding.UTF8.GetBytes("bad key");
        Span<byte> code = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(code, 45000001);
        err.Write(code);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)msg.Length);
        err.Write(len);
        err.Write(msg);
        var error = VolcAsrProtocol.Parse(err.ToArray());
        Assert.Equal("error", error.Kind);
        Assert.Contains("45000001", error.ErrorMessage);
    }
}
