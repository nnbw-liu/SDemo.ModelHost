using System.Net.Http.Headers;
using System.Text;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;
using SDemo.ModelHost.Storage;

namespace SDemo.ModelHost.CloudProviders;

/// <summary>
/// 云端 OpenAI 兼容 Provider 转发。请求体由 Host 统一解析并把 model 换成 upstreamModel，
/// 这里只负责出站、Bearer Key、超时与错误脱敏；任何日志不记录 Key、请求体或上游错误正文。
/// </summary>
public sealed class OpenAiCompatibleBackendInvoker : IBackendInvoker, IMultipartBackendInvoker, IVolcAsrInvoker, IDisposable
{
    private readonly ModelHostStore _store;
    private readonly ISecretStore _secrets;
    private readonly Action<string>? _log;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public OpenAiCompatibleBackendInvoker(ModelHostStore store, ISecretStore secrets, Action<string>? log = null)
    {
        _store = store;
        _secrets = secrets;
        _log = log;
    }

    public async Task<BackendResponse> InvokeAsync(
        AliasRecord alias,
        string endpoint,
        byte[] requestBody,
        bool stream,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(alias.ProviderId))
        {
            throw ModelHostException.BackendUnavailable("云端别名未配置 Provider。");
        }

        var provider = _store.GetProvider(alias.ProviderId!);
        if (provider is null || !provider.Enabled)
        {
            throw ModelHostException.BackendUnavailable("云端 Provider 未配置或已停用。");
        }

        if (!string.Equals(provider.Kind, "openai-compatible", StringComparison.OrdinalIgnoreCase))
        {
            throw ModelHostException.BackendUnavailable($"未支持的 Provider 类型：{provider.Kind}");
        }

        var url = $"{provider.BaseUrl.TrimEnd('/')}/{endpoint.TrimStart('/')}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        var content = new ByteArrayContent(requestBody);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Content = content;

        var apiKey = string.IsNullOrWhiteSpace(provider.ApiKeySecretName)
            ? null
            : _secrets.GetSecret(provider.ApiKeySecretName!);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeoutSeconds = Math.Clamp(
            alias.TimeoutSeconds > 0 ? alias.TimeoutSeconds : provider.TimeoutSeconds,
            1,
            3600);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var timeout = timeoutCts.Token;

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw ModelHostException.Timeout("云端模型调用超时。", ex);
        }
        catch (HttpRequestException ex)
        {
            _log?.Invoke($"云端 Provider 不可达：provider={provider.Id}");
            throw ModelHostException.BackendUnavailable("云端模型服务不可达。", ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            _log?.Invoke($"云端 Provider 返回非成功状态：provider={provider.Id} status={status}");
            throw ModelHostException.BackendError($"云端模型服务返回错误（HTTP {status}）。");
        }

        var contentType = response.Content.Headers.ContentType?.ToString()
            ?? (stream ? "text/event-stream; charset=utf-8" : "application/json; charset=utf-8");

        if (stream)
        {
            var body = await response.Content.ReadAsStreamAsync(timeout).ConfigureAwait(false);
            return BackendResponse.FromStream(
                body,
                contentType,
                () =>
                {
                    response.Dispose();
                    return ValueTask.CompletedTask;
                });
        }

        try
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout).ConfigureAwait(false);
            response.Dispose();
            return BackendResponse.FromBytes(bytes, contentType);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            response.Dispose();
            throw ModelHostException.Timeout("云端模型调用超时。", ex);
        }
        catch (HttpRequestException ex)
        {
            response.Dispose();
            throw ModelHostException.BackendError("云端模型响应读取失败。", ex);
        }
    }

    public async Task<BackendResponse> InvokeMultipartAsync(
        AliasRecord alias,
        string endpoint,
        byte[] multipartBody,
        string contentType,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(alias.ProviderId))
        {
            throw ModelHostException.BackendUnavailable("云端别名未配置 Provider。");
        }

        var provider = _store.GetProvider(alias.ProviderId!);
        if (provider is null || !provider.Enabled)
        {
            throw ModelHostException.BackendUnavailable("云端 Provider 未配置或已停用。");
        }

        var url = $"{provider.BaseUrl.TrimEnd('/')}/{endpoint.TrimStart('/')}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        var content = new ByteArrayContent(multipartBody);
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        request.Content = content;
        var apiKey = string.IsNullOrWhiteSpace(provider.ApiKeySecretName) ? null : _secrets.GetSecret(provider.ApiKeySecretName!);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(alias.TimeoutSeconds > 0 ? alias.TimeoutSeconds : provider.TimeoutSeconds, 1, 3600)));
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw ModelHostException.Timeout("云端模型调用超时。", ex);
        }
        catch (HttpRequestException ex)
        {
            _log?.Invoke($"云端 Provider 不可达：provider={provider.Id}");
            throw ModelHostException.BackendUnavailable("云端模型服务不可达。", ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            _log?.Invoke($"云端 Provider 返回非成功状态：provider={provider.Id} status={status}");
            throw ModelHostException.BackendError($"云端模型服务返回错误（HTTP {status}）。");
        }

        try
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
            var responseContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json; charset=utf-8";
            response.Dispose();
            return BackendResponse.FromBytes(bytes, responseContentType);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            response.Dispose();
            throw ModelHostException.Timeout("云端模型调用超时。", ex);
        }
        catch (HttpRequestException ex)
        {
            response.Dispose();
            throw ModelHostException.BackendError("云端模型响应读取失败。", ex);
        }
    }

    public async Task<BackendResponse> InvokeVolcAsrAsync(
        AliasRecord alias,
        byte[] pcm16kMono,
        double durationSeconds,
        string? language,
        string? prompt,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(alias.ProviderId))
            throw ModelHostException.BackendUnavailable("云端别名未配置 Provider。");
        var provider = _store.GetProvider(alias.ProviderId!);
        if (provider is null || !provider.Enabled)
            throw ModelHostException.BackendUnavailable("云端 Provider 未配置或已停用。");
        var apiKey = string.IsNullOrWhiteSpace(provider.ApiKeySecretName) ? null : _secrets.GetSecret(provider.ApiKeySecretName!);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw ModelHostException.BackendUnavailable("volc-asr 需要 API Key。");

        var url = ResolveVolcUrl(provider.BaseUrl);
        var resourceId = !string.IsNullOrWhiteSpace(alias.UpstreamModel) && alias.UpstreamModel!.StartsWith("volc.", StringComparison.Ordinal)
            ? alias.UpstreamModel!
            : "volc.seedasr.sauc.duration";
        var requestId = Guid.NewGuid().ToString("D");

        using var ws = new System.Net.WebSockets.ClientWebSocket();
        ws.Options.SetRequestHeader("X-Api-Key", apiKey!);
        ws.Options.SetRequestHeader("X-Api-Resource-Id", resourceId);
        ws.Options.SetRequestHeader("X-Api-Request-Id", requestId);
        ws.Options.SetRequestHeader("X-Api-Sequence", "-1");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(alias.TimeoutSeconds > 0 ? alias.TimeoutSeconds : provider.TimeoutSeconds, 1, 3600)));
        var ct = timeoutCts.Token;
        try
        {
            await ws.ConnectAsync(new Uri(url), ct).ConfigureAwait(false);
            var fullClient = new System.Text.Json.Nodes.JsonObject
            {
                ["user"] = new System.Text.Json.Nodes.JsonObject { ["uid"] = "sdemo-modelhost" },
                ["audio"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["format"] = "pcm",
                    ["codec"] = "raw",
                    ["rate"] = 16000,
                    ["bits"] = 16,
                    ["channel"] = 1,
                },
                ["request"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["model_name"] = "bigmodel",
                    ["show_utterances"] = true,
                },
            };
            await ws.SendAsync(
                VolcAsrProtocol.BuildFullClientFrame(fullClient.ToJsonString()),
                System.Net.WebSockets.WebSocketMessageType.Binary,
                true, ct).ConfigureAwait(false);

            var seq = 2;
            const int chunkBytes = 6400; // 200 ms / 16k mono s16le
            if (pcm16kMono.Length == 0)
            {
                await ws.SendAsync(VolcAsrProtocol.BuildAudioFrame([], seq, true),
                    System.Net.WebSockets.WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
            }
            else
            {
                for (var offset = 0; offset < pcm16kMono.Length; offset += chunkBytes)
                {
                    var len = Math.Min(chunkBytes, pcm16kMono.Length - offset);
                    var chunk = pcm16kMono.AsSpan(offset, len).ToArray();
                    var last = offset + len >= pcm16kMono.Length;
                    await ws.SendAsync(VolcAsrProtocol.BuildAudioFrame(chunk, seq, last),
                        System.Net.WebSockets.WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                    seq++;
                }
            }

            var finalText = string.Empty;
            var utterances = new List<System.Text.Json.JsonElement>();
            var buffer = new byte[64 * 1024];
            while (ws.State == System.Net.WebSockets.WebSocketState.Open && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                System.Net.WebSockets.WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                    {
                        break;
                    }

                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                {
                    break;
                }

                var frame = VolcAsrProtocol.Parse(ms.ToArray());
                if (frame.Kind == "error")
                {
                    throw ModelHostException.BackendError("火山 ASR 返回错误。");
                }

                if (frame.Kind != "server" || string.IsNullOrWhiteSpace(frame.Json))
                {
                    if (VolcAsrProtocol.IsTerminal(frame)) break;
                    continue;
                }

                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(frame.Json!);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("result", out var resultElement))
                    {
                        foreach (var item in EnumerateResults(resultElement))
                        {
                            if (item.TryGetProperty("text", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String)
                            {
                                var text = t.GetString();
                                if (!string.IsNullOrEmpty(text)) finalText = text!;
                            }

                            if (item.TryGetProperty("utterances", out var utts) && utts.ValueKind == System.Text.Json.JsonValueKind.Array)
                            {
                                utterances.Clear();
                                foreach (var u in utts.EnumerateArray()) utterances.Add(u.Clone());
                            }
                        }
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                }

                if (VolcAsrProtocol.IsTerminal(frame)) break;
            }

            if (!string.IsNullOrWhiteSpace(finalText) && utterances.Count > 0)
            {
                // 已经拿到整段最终文本，同时保留 utterances 做时间戳。
            }
            else if (string.IsNullOrWhiteSpace(finalText) && utterances.Count > 0)
            {
                finalText = string.Concat(utterances.Select(u =>
                    u.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty));
            }

            var langOut = string.IsNullOrWhiteSpace(language) ? "unknown" : language!.Trim().ToLowerInvariant();
            if (langOut is "zh-cn" or "zh") langOut = "zh";
            else if (langOut is "en-us" or "en") langOut = "en";
            var segments = new System.Text.Json.Nodes.JsonArray();
            var index = 0;
            foreach (var u in utterances)
            {
                var ut = u.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(ut)) continue;
                var start = u.TryGetProperty("start_time", out var s) && s.TryGetDouble(out var sv) ? sv / 1000.0 : 0;
                var end = u.TryGetProperty("end_time", out var e) && e.TryGetDouble(out var ev) ? ev / 1000.0 : durationSeconds;
                segments.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["id"] = index++,
                    ["start"] = Math.Round(start, 3),
                    ["end"] = Math.Round(end, 3),
                    ["text"] = ut,
                });
            }

            if (segments.Count == 0 && !string.IsNullOrWhiteSpace(finalText))
            {
                segments.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["id"] = 0,
                    ["start"] = 0.0,
                    ["end"] = Math.Round(durationSeconds, 3),
                    ["text"] = finalText,
                });
            }

            var normalized = new System.Text.Json.Nodes.JsonObject
            {
                ["text"] = finalText,
                ["language"] = langOut,
                ["duration"] = Math.Round(durationSeconds, 3),
                ["segments"] = segments,
            };
            return BackendResponse.FromBytes(Encoding.UTF8.GetBytes(normalized.ToJsonString()));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw ModelHostException.Timeout("火山 ASR 调用超时。", ex);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or InvalidOperationException)
        {
            throw ModelHostException.BackendError("火山 ASR 连接失败。", ex);
        }
        finally
        {
            try
            {
                if (ws.State == System.Net.WebSockets.WebSocketState.Open)
                    await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static string ResolveVolcUrl(string baseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(baseUrl) ? "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async" : baseUrl.Trim();
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) raw = "wss://" + raw["https://".Length..];
        else if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) raw = "ws://" + raw["http://".Length..];
        else if (!raw.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) && !raw.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            raw = "wss://" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return raw;
        if (!string.IsNullOrEmpty(uri.AbsolutePath) && uri.AbsolutePath != "/") return raw.TrimEnd('/');
        return raw.TrimEnd('/') + "/api/v3/sauc/bigmodel_async";
    }

    private static IEnumerable<System.Text.Json.JsonElement> EnumerateResults(System.Text.Json.JsonElement resultElement)
    {
        if (resultElement.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in resultElement.EnumerateArray()) yield return item;
        }
        else if (resultElement.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            yield return resultElement;
        }
    }

    public void Dispose() => _http.Dispose();
}
