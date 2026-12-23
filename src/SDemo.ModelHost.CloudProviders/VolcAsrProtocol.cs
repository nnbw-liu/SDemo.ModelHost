using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace SDemo.ModelHost.CloudProviders;

public sealed record VolcServerFrame(string Kind, int? Sequence, int Flags, string? Json, string? ErrorMessage);

/// <summary>火山引擎豆包流式 ASR v3 WebSocket 二进制帧协议（大端；模型 2.0 推荐）。</summary>
public static class VolcAsrProtocol
{
    private const byte ProtocolVersion = 0b0001;
    private const byte HeaderSize = 0b0001;
    private const byte MsgFullClient = 0b0001;
    private const byte MsgAudioOnly = 0b0010;
    private const byte MsgFullServer = 0b1001;
    private const byte MsgError = 0b1111;
    private const byte SerialNone = 0b0000;
    private const byte SerialJson = 0b0001;
    private const byte CompNone = 0b0000;
    private const byte CompGzip = 0b0001;

    public static byte[] BuildFullClientFrame(string jsonPayload)
    {
        var body = GzipJson(jsonPayload);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)((ProtocolVersion << 4) | HeaderSize));
        ms.WriteByte((byte)((MsgFullClient << 4) | 0b0001));
        ms.WriteByte((byte)((SerialJson << 4) | CompGzip));
        ms.WriteByte(0);
        WriteInt32(ms, 1);
        WriteUInt32(ms, (uint)body.Length);
        ms.Write(body);
        return ms.ToArray();
    }

    public static byte[] BuildAudioFrame(byte[] pcm, int sequence, bool last)
    {
        var body = GzipBytes(pcm);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)((ProtocolVersion << 4) | HeaderSize));
        ms.WriteByte((byte)((MsgAudioOnly << 4) | (last ? 0b0011 : 0b0001)));
        ms.WriteByte((byte)((SerialNone << 4) | CompGzip));
        ms.WriteByte(0);
        WriteInt32(ms, last ? -Math.Abs(sequence) : Math.Abs(sequence));
        WriteUInt32(ms, (uint)body.Length);
        ms.Write(body);
        return ms.ToArray();
    }

    public static VolcServerFrame Parse(byte[] frame)
    {
        if (frame.Length < 4)
        {
            return new VolcServerFrame("invalid", null, 0, null, "frame too short");
        }

        var headerBytes = (frame[0] & 0x0F) * 4;
        if (headerBytes <= 0 || headerBytes > frame.Length)
        {
            return new VolcServerFrame("invalid", null, 0, null, "invalid header");
        }

        var msgType = (byte)(frame[1] >> 4);
        var flags = frame[1] & 0x0F;
        var comp = frame[2] & 0x0F;
        var pos = headerBytes;
        if (msgType == MsgError)
        {
            if (pos + 8 > frame.Length) return new VolcServerFrame("error", null, flags, null, "error frame too short");
            var code = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(pos, 4));
            var size = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(pos + 4, 4));
            pos += 8;
            var len = (int)Math.Min(size, (uint)Math.Max(0, frame.Length - pos));
            var message = Encoding.UTF8.GetString(MaybeGunzip(frame.AsSpan(pos, len).ToArray(), comp));
            return new VolcServerFrame("error", null, flags, null, $"volc error {code}: {message}");
        }

        if (msgType == MsgFullServer)
        {
            int? sequence = null;
            if ((flags & 0b0001) != 0)
            {
                if (pos + 4 > frame.Length) return new VolcServerFrame("invalid", null, flags, null, "missing sequence");
                sequence = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(pos, 4));
                pos += 4;
            }

            if (pos + 4 > frame.Length) return new VolcServerFrame("invalid", sequence, flags, null, "missing size");
            var size = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(pos, 4));
            pos += 4;
            var len = (int)Math.Min(size, (uint)Math.Max(0, frame.Length - pos));
            var raw = MaybeGunzip(frame.AsSpan(pos, len).ToArray(), comp);
            var json = Encoding.UTF8.GetString(raw);
            return new VolcServerFrame("server", sequence, flags, json, null);
        }

        return new VolcServerFrame("other", null, flags, null, null);
    }

    public static bool IsTerminal(VolcServerFrame frame) =>
        frame.Kind == "server" && ((frame.Flags & 0b0010) != 0 || (frame.Sequence.HasValue && frame.Sequence.Value < 0));

    private static byte[] GzipJson(string json) => GzipBytes(Encoding.UTF8.GetBytes(json));

    private static byte[] GzipBytes(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(data);
        }

        return ms.ToArray();
    }

    private static byte[] MaybeGunzip(byte[] data, int comp)
    {
        if (data.Length == 0 || comp != CompGzip)
        {
            return data;
        }

        try
        {
            using var input = new MemoryStream(data);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gz.CopyTo(output);
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return data;
        }
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }
}
