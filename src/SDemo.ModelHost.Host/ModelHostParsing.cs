using System.Text;
using System.Text.RegularExpressions;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Host;

internal sealed record MultipartPart(string Name, string? FileName, string? ContentType, byte[] Data);

internal static class MultipartFormParser
{
    public static IReadOnlyList<MultipartPart> Parse(byte[] body, string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)
            || !contentType.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            throw ModelHostException.BadRequest("音频转写请求必须是 multipart/form-data。");
        }

        var boundary = ExtractBoundary(contentType);
        if (string.IsNullOrWhiteSpace(boundary))
        {
            throw ModelHostException.BadRequest("multipart 缺少 boundary。");
        }

        var delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        var crlfDelimiter = Encoding.ASCII.GetBytes("\r\n--" + boundary);
        var headerSeparator = "\r\n\r\n"u8.ToArray();
        var first = IndexOf(body, delimiter, 0);
        if (first < 0)
        {
            throw ModelHostException.BadRequest("multipart 格式不合法。");
        }

        var parts = new List<MultipartPart>();
        var position = first + delimiter.Length;
        while (position < body.Length)
        {
            if (position + 2 <= body.Length && body[position] == '-' && body[position + 1] == '-')
            {
                break;
            }

            if (position + 2 <= body.Length && body[position] == '\r' && body[position + 1] == '\n')
            {
                position += 2;
            }

            var headerEnd = IndexOf(body, headerSeparator, position);
            if (headerEnd < 0)
            {
                throw ModelHostException.BadRequest("multipart part 缺少头部。");
            }

            var headers = Encoding.UTF8.GetString(body, position, headerEnd - position);
            var dataStart = headerEnd + headerSeparator.Length;
            var nextBoundary = IndexOf(body, crlfDelimiter, dataStart);
            if (nextBoundary < 0)
            {
                break;
            }

            var data = body[dataStart..nextBoundary];
            var name = ExtractHeaderParam(headers, "name") ?? string.Empty;
            var fileName = ExtractHeaderParam(headers, "filename");
            var partContentType = ExtractContentType(headers);
            parts.Add(new MultipartPart(name, fileName, partContentType, data));
            position = nextBoundary + 2 + delimiter.Length;
        }

        return parts;
    }

    private static string? ExtractBoundary(string contentType)
    {
        foreach (var segment in contentType.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))
            {
                return segment["boundary=".Length..].Trim().Trim('"');
            }
        }

        return null;
    }

    private static string? ExtractHeaderParam(string headers, string name)
    {
        var match = Regex.Match(
            headers,
            $@"(?:^|;)\s*{Regex.Escape(name)}\s*=\s*""([^""]*)""",
            RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        match = Regex.Match(
            headers,
            $@"(?:^|;)\s*{Regex.Escape(name)}\s*=\s*([^;\r\n]+)",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static string? ExtractContentType(string headers)
    {
        var match = Regex.Match(headers, @"(?:^|\r\n)Content-Type\s*:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start)
    {
        if (needle.Length == 0 || start >= haystack.Length)
        {
            return -1;
        }

        return haystack.AsSpan(start).IndexOf(needle) is var index && index >= 0 ? start + index : -1;
    }
}

internal static class MultipartFormWriter
{
    public static byte[] Build(
        string boundary,
        params (string Name, string? FileName, string? ContentType, byte[] Data)[] parts)
    {
        using var stream = new MemoryStream();
        foreach (var part in parts)
        {
            var disposition = part.FileName is null
                ? $"form-data; name=\"{part.Name}\""
                : $"form-data; name=\"{part.Name}\"; filename=\"{part.FileName}\"";
            var header = $"--{boundary}\r\nContent-Disposition: {disposition}\r\n";
            if (!string.IsNullOrWhiteSpace(part.ContentType))
            {
                header += $"Content-Type: {part.ContentType}\r\n";
            }

            header += "\r\n";
            var headerBytes = Encoding.UTF8.GetBytes(header);
            stream.Write(headerBytes);
            stream.Write(part.Data);
            stream.Write("\r\n"u8);
        }

        var tail = Encoding.UTF8.GetBytes($"--{boundary}--\r\n");
        stream.Write(tail);
        return stream.ToArray();
    }
}

internal sealed record WavInfo(int SampleRate, int Channels, int BitsPerSample, double DurationSeconds);

internal static class WavFormat
{
    public static WavInfo Parse(byte[] data)
    {
        if (data.Length < 44
            || data[0] != 'R' || data[1] != 'I' || data[2] != 'F' || data[3] != 'F'
            || data[8] != 'W' || data[9] != 'A' || data[10] != 'V' || data[11] != 'E')
        {
            throw ModelHostException.BadRequest("仅支持 WAV（RIFF/WAVE）音频。");
        }

        int channels = 0;
        int sampleRate = 0;
        int bitsPerSample = 0;
        int byteRate = 0;
        long dataSize = 0;
        var position = 12;
        while (position + 8 <= data.Length)
        {
            var id = Encoding.ASCII.GetString(data, position, 4);
            var size = BitConverter.ToInt32(data, position + 4);
            if (size < 0)
            {
                throw ModelHostException.BadRequest("WAV 数据块大小非法。");
            }

            var body = position + 8;
            if (id == "fmt " && size >= 16 && body + 16 <= data.Length)
            {
                channels = BitConverter.ToInt16(data, body + 2);
                sampleRate = BitConverter.ToInt32(data, body + 4);
                byteRate = BitConverter.ToInt32(data, body + 8);
                bitsPerSample = BitConverter.ToInt16(data, body + 14);
            }
            else if (id == "data")
            {
                dataSize = Math.Min(size, data.Length - body);
                break;
            }

            position = body + size + (size % 2);
        }

        if (channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0)
        {
            throw ModelHostException.BadRequest("WAV 缺少合法的 fmt 块。");
        }

        if (byteRate <= 0)
        {
            byteRate = sampleRate * channels * Math.Max(1, bitsPerSample / 8);
        }

        if (byteRate <= 0)
        {
            throw ModelHostException.BadRequest("WAV 格式参数非法。");
        }

        if (dataSize == 0 && data.Length > 44)
        {
            dataSize = data.Length - 44;
        }

        var duration = dataSize / (double)byteRate;
        return new WavInfo(sampleRate, channels, bitsPerSample, Math.Max(0, duration));
    }

    public static (WavInfo Info, byte[] Pcm) ExtractPcm16kMono(byte[] data)
    {
        var info = Parse(data);
        if (info.SampleRate != 16000 || info.Channels != 1 || info.BitsPerSample != 16)
        {
            throw ModelHostException.BadRequest("异步转写音频需 16 kHz / 单声道 / 16-bit WAV。");
        }

        var position = 12;
        while (position + 8 <= data.Length)
        {
            var id = Encoding.ASCII.GetString(data, position, 4);
            var size = BitConverter.ToInt32(data, position + 4);
            if (size < 0)
            {
                throw ModelHostException.BadRequest("WAV 数据块大小非法。");
            }

            var body = position + 8;
            if (id == "data")
            {
                var length = Math.Min(size, data.Length - body);
                if (length <= 0)
                {
                    break;
                }

                return (info, data.AsSpan(body, length).ToArray());
            }

            position = body + size + (size % 2);
        }

        throw ModelHostException.BadRequest("WAV 缺少 data 块。");
    }

    public static byte[] WrapPcm16kMono(byte[] pcm)
    {
        var result = new byte[44 + pcm.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(result, 0);
        BitConverter.GetBytes(36 + pcm.Length).CopyTo(result, 4);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(result, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(result, 12);
        BitConverter.GetBytes(16).CopyTo(result, 16);
        BitConverter.GetBytes((short)1).CopyTo(result, 20);
        BitConverter.GetBytes((short)1).CopyTo(result, 22);
        BitConverter.GetBytes(16000).CopyTo(result, 24);
        BitConverter.GetBytes(32000).CopyTo(result, 28);
        BitConverter.GetBytes((short)2).CopyTo(result, 32);
        BitConverter.GetBytes((short)16).CopyTo(result, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(result, 36);
        BitConverter.GetBytes(pcm.Length).CopyTo(result, 40);
        pcm.CopyTo(result, 44);
        return result;
    }
}

internal static class AsrTextParser
{
    private static readonly Regex ControlToken = new(@"<\|[A-Za-z0-9_]+\|>", RegexOptions.Compiled);
    private static readonly Regex LanguageRegex = new(
        @"^\s*language\s*[:：]?\s*([A-Za-z][A-Za-z\-]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FenceRegex = new(@"^```[^\n]*\n?|```\s*$", RegexOptions.Compiled);

    public static (string Text, string? Language) Parse(string? content, string? reasoningContent)
    {
        var raw = ControlToken.Replace((content ?? string.Empty).Replace("\r\n", "\n").Trim(), string.Empty).Trim();
        string? language = null;
        const string tag = "<asr_text>";
        var tagIndex = raw.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
        string text;
        if (tagIndex >= 0)
        {
            var head = raw[..tagIndex];
            var match = LanguageRegex.Match(head);
            if (match.Success)
            {
                language = match.Groups[1].Value.Trim();
            }

            text = raw[(tagIndex + tag.Length)..];
        }
        else
        {
            var match = LanguageRegex.Match(raw);
            if (match.Success)
            {
                language = match.Groups[1].Value.Trim();
                text = raw[match.Length..];
            }
            else
            {
                text = raw;
            }
        }

        if (language is null && !string.IsNullOrWhiteSpace(reasoningContent))
        {
            var match = LanguageRegex.Match(ControlToken.Replace(reasoningContent.Trim(), string.Empty));
            if (match.Success)
            {
                language = match.Groups[1].Value.Trim();
            }
        }

        text = FenceRegex.Replace(text, string.Empty);
        text = Regex.Replace(text, @"[ \t]+", " ").Trim();
        return (text, language);
    }

    public static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        var value = language.Trim();
        return value.ToLowerInvariant() switch
        {
            "chinese" or "mandarin" or "zh" or "zh-cn" => "zh",
            "english" or "en" or "en-us" => "en",
            "japanese" or "ja" => "ja",
            "korean" or "ko" => "ko",
            _ => value,
        };
    }
}
