using System.Text;
using System.Text.Json.Nodes;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Host;

internal sealed record AsrTranscribeResult(
    string Text,
    string? Language,
    int? PromptTokens,
    int? CompletionTokens,
    int? TotalTokens);

/// <summary>
/// 实时转写会话处理器：把 16 kHz / 单声道 / s16le PCM 按句累积，
/// 周期性重转当前整句（上下文随整句增长而更新），只把更完整的整句文本作为修订事件发出；
/// 静音或达到上限时定稿并进入下一句。
/// </summary>
internal sealed class StreamingAsrProcessor
{
    private const int BytesPerSecond = 16000 * 2;
    private const int FirstPartialBytes = BytesPerSecond * 2; // 2s 首次出字
    private const int NextPartialBytes = BytesPerSecond * 3 / 2; // 之后每 1.5s 修订
    private const int MaxUtteranceBytes = BytesPerSecond * 15;
    private const int MinFinalBytes = BytesPerSecond; // 至少 1s 才定稿
    private const double SilenceThreshold = 250;
    private const int EndSilenceMs = 1100;

    private readonly string _aliasId;
    private readonly string _modelName;
    private readonly string? _prompt;
    private readonly Func<byte[], string?, CancellationToken, Task<AsrTranscribeResult>> _transcribe;
    private readonly Func<JsonObject, Task> _emit;

    private readonly MemoryStream _utterance = new();
    private int _utteranceSeq = 1;
    private long _utteranceStartMs;
    private long _totalMs;
    private int _revision;
    private int _bytesAtLastPartial;
    private int _silenceMs;
    private bool _speechSeen;
    private string _lastText = string.Empty;
    private string? _lastLanguage;
    private int _utteranceCount;
    private long _promptTokens;
    private long _completionTokens;
    private long _totalTokens;

    public StreamingAsrProcessor(
        AliasRecord alias,
        string? prompt,
        Func<byte[], string?, CancellationToken, Task<AsrTranscribeResult>> transcribe,
        Func<JsonObject, Task> emit)
    {
        _aliasId = alias.Id;
        _modelName = Path.GetFileName(alias.LocalModelPath) ?? alias.Id;
        _prompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();
        _transcribe = transcribe;
        _emit = emit;
    }

    public long TotalMs => _totalMs;

    public (long Prompt, long Completion, long Total) Tokens =>
        (_promptTokens, _completionTokens, _totalTokens);

    public string? LastLanguage => _lastLanguage;

    public async Task AppendAudioAsync(byte[] pcm, CancellationToken cancellationToken)
    {
        if (pcm.Length == 0)
        {
            return;
        }

        if ((pcm.Length & 1) == 1)
        {
            throw ModelHostException.BadRequest("PCM 音频必须是 16-bit 小端样本。");
        }

        UpdateSilence(pcm);
        _utterance.Write(pcm);
        _totalMs += (long)Math.Round(pcm.Length * 1000.0 / BytesPerSecond);

        var sinceLast = _utterance.Length - _bytesAtLastPartial;
        var threshold = _revision == 0 ? FirstPartialBytes : NextPartialBytes;
        if (sinceLast >= threshold && _utterance.Length >= FirstPartialBytes)
        {
            await TryPartialAsync(cancellationToken).ConfigureAwait(false);
        }

        var utteranceMs = _utterance.Length * 1000L / BytesPerSecond;
        if ((_speechSeen && _silenceMs >= EndSilenceMs && utteranceMs >= 1000)
            || _utterance.Length >= MaxUtteranceBytes)
        {
            await FinalizeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task FinishAsync(CancellationToken cancellationToken)
    {
        await FinalizeAsync(cancellationToken).ConfigureAwait(false);
        await _emit(new JsonObject
        {
            ["type"] = "done",
            ["utterances"] = _utteranceCount,
            ["durationMs"] = _totalMs,
        }).ConfigureAwait(false);
    }

    private async Task TryPartialAsync(CancellationToken cancellationToken)
    {
        if (_utterance.Length == 0)
        {
            return;
        }

        var pcm = _utterance.ToArray();
        var result = await TranscribeSafeAsync(pcm, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return;
        }

        _bytesAtLastPartial = (int)_utterance.Length;
        var text = result.Text.Trim();
        if (text.Length == 0 || string.Equals(text, _lastText, StringComparison.Ordinal))
        {
            return;
        }

        var stable = _lastText.Length == 0 ? string.Empty : CommonPrefix(_lastText, text);
        _lastText = text;
        _lastLanguage = result.Language ?? _lastLanguage;
        _revision++;
        await _emit(new JsonObject
        {
            ["type"] = "partial",
            ["utteranceId"] = UtteranceId(),
            ["revision"] = _revision,
            ["startMs"] = _utteranceStartMs,
            ["endMs"] = _utteranceStartMs + (long)Math.Round(_utterance.Length * 1000.0 / BytesPerSecond),
            ["text"] = text,
            ["stableText"] = stable,
        }).ConfigureAwait(false);
    }

    private async Task FinalizeAsync(CancellationToken cancellationToken)
    {
        if (_utterance.Length == 0)
        {
            return;
        }

        var pcm = _utterance.ToArray();
        var bytes = _utterance.Length;
        var startMs = _utteranceStartMs;
        var endMs = _utteranceStartMs + (long)Math.Round(bytes * 1000.0 / BytesPerSecond);

        var finalText = _lastText;
        var language = _lastLanguage;
        if (_revision == 0 || bytes > _bytesAtLastPartial || finalText.Length == 0)
        {
            var result = await TranscribeSafeAsync(pcm, cancellationToken).ConfigureAwait(false);
            if (result is not null && result.Text.Trim().Length > 0)
            {
                finalText = result.Text.Trim();
                language = result.Language ?? language;
                if (!string.Equals(finalText, _lastText, StringComparison.Ordinal))
                {
                    _revision++;
                }
            }
        }

        _utteranceCount++;
        if (finalText.Length > 0)
        {
            await _emit(new JsonObject
            {
                ["type"] = "final",
                ["utteranceId"] = UtteranceId(),
                ["revision"] = Math.Max(1, _revision),
                ["startMs"] = startMs,
                ["endMs"] = endMs,
                ["text"] = finalText,
                ["language"] = language,
            }).ConfigureAwait(false);
        }

        _utterance.SetLength(0);
        _utteranceStartMs = _totalMs;
        _revision = 0;
        _bytesAtLastPartial = 0;
        _silenceMs = 0;
        _speechSeen = false;
        _lastText = string.Empty;
        _lastLanguage = null;
        _utteranceSeq++;
    }

    private async Task<AsrTranscribeResult?> TranscribeSafeAsync(byte[] pcm, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _transcribe(pcm, _prompt, cancellationToken).ConfigureAwait(false);
            _promptTokens += result.PromptTokens ?? 0;
            _completionTokens += result.CompletionTokens ?? 0;
            _totalTokens += result.TotalTokens ?? 0;
            return result;
        }
        catch (ModelHostException ex)
        {
            await _emit(new JsonObject
            {
                ["type"] = "error",
                ["code"] = ex.Code,
                ["message"] = ex.Message,
            }).ConfigureAwait(false);
            return null;
        }
    }

    private void UpdateSilence(byte[] pcm)
    {
        long sum = 0;
        var samples = pcm.Length / 2;
        for (var i = 0; i < samples; i++)
        {
            var sample = BitConverter.ToInt16(pcm, i * 2);
            sum += Math.Abs((int)sample);
        }

        var average = samples == 0 ? 0 : sum / (double)samples;
        var chunkMs = (int)Math.Round(pcm.Length * 1000.0 / BytesPerSecond);
        if (average >= SilenceThreshold)
        {
            _speechSeen = true;
            _silenceMs = 0;
        }
        else if (_speechSeen)
        {
            _silenceMs += chunkMs;
        }
    }

    private string UtteranceId() => $"u{_utteranceSeq}";

    private static string CommonPrefix(string left, string right)
    {
        var max = Math.Min(left.Length, right.Length);
        var length = 0;
        while (length < max && left[length] == right[length])
        {
            length++;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        // 稳定前缀只保留到最后一个标点或至少一个完整片段，避免把半个字当稳定区。
        var boundary = -1;
        for (var i = length - 1; i >= 0; i--)
        {
            if (char.IsPunctuation(left[i]) || char.IsWhiteSpace(left[i]))
            {
                boundary = i + 1;
                break;
            }
        }

        return boundary > 0 ? left[..boundary] : left[..Math.Min(length, Math.Max(0, left.Length - 1))];
    }
}
