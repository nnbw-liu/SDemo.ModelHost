using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;

namespace SDemo.ModelHost.Host;

/// <summary>
/// 回环 HTTP 网关（OpenAI 兼容面）。只监听 127.0.0.1，仅接受回环 Host；
/// 除 /v1/health 外全部校验 Bearer per-app token。日志/审计不记正文和 Key。
/// </summary>
public sealed partial class ModelHostServer : IDisposable
{
    private const int MaxRerankDocuments = 512;

    private readonly ModelHostService _service;
    private readonly IBackendInvoker _localBackend;
    private readonly IBackendInvoker _cloudBackend;
    private readonly LocalRequestScheduler _scheduler;
    private readonly string _localDataDirectory;
    private readonly string _jobsDirectory;
    private readonly Action<string>? _log;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    private HttpListener? _listener;
    private Task? _loop;
    private int _stopped;

    public ModelHostServer(
        ModelHostService service,
        IBackendInvoker localBackend,
        IBackendInvoker cloudBackend,
        Action<string>? log = null,
        LocalRequestScheduler? scheduler = null,
        string? localDataDirectory = null,
        string? adminToken = null)
    {
        _adminToken = adminToken;
        _service = service;
        _localBackend = localBackend;
        _cloudBackend = cloudBackend;
        _scheduler = scheduler ?? new LocalRequestScheduler();
        _log = log;
        _localDataDirectory = localDataDirectory ?? ModelHostPaths.DefaultLocalDataDirectory;
        _jobsDirectory = ModelHostPaths.JobsDirectory(_localDataDirectory);
        Directory.CreateDirectory(_jobsDirectory);
        _jobQueue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    }

    public int Port { get; private set; }

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public void Start(int port = 0)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var candidate = port > 0 && attempt == 0 ? port : FindFreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{candidate}/");
            try
            {
                listener.Start();
                _listener = listener;
                Port = candidate;
                _loop = Task.Run(LoopAsync);
                StartJobWorker();
                _log?.Invoke($"ModelHost 已启动：{BaseUrl}");
                return;
            }
            catch (HttpListenerException ex)
            {
                last = ex;
                listener.Close();
                _log?.Invoke($"绑定 {candidate} 失败：{ex.Message}");
            }
        }

        throw new InvalidOperationException("无法绑定本机回环端口。", last);
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        StopJobWorker();
        try
        {
            _listener?.Stop();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        Stop();
        try
        {
            _listener?.Close();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }

    public static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task LoopAsync()
    {
        while (_stopped == 0)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener!.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_stopped == 1)
            {
                return;
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var call = new CallContext { RequestId = ModelHostIds.NewRequestId(), StartedAt = DateTimeOffset.UtcNow.ToString("O") };
        response.Headers[ModelHostConstants.RequestIdHeader] = call.RequestId;

        var stopwatch = Stopwatch.StartNew();
        var path = request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
        if (path.Length == 0)
        {
            path = "/";
        }

        try
        {
            if (!IsLoopbackHost(request))
            {
                throw new ModelHostException(ModelHostErrorCodes.BadRequest, "只接受本机回环 Host。");
            }

            if (path is "/v1/health" or "/health")
            {
                await WriteJsonAsync(response, 200, new
                {
                    ok = true,
                    appId = ModelHostConstants.AppId,
                    version = ModelHostConstants.AppVersion,
                    protocolVersion = ModelHostConstants.ProtocolVersion,
                    uptimeSeconds = (int)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds,
                }).ConfigureAwait(false);
                return;
            }

            if (path == "/admin" || path.StartsWith("/v1/admin/", StringComparison.Ordinal))
            {
                await HandleAdminAsync(request, response, path).ConfigureAwait(false);
                return;
            }

            call.AppId = Authenticate(request);
            if (call.AppId is null)
            {
                throw ModelHostException.AuthFailed("缺少或无效的 Bearer token。");
            }

            switch (path)
            {
                case "/v1/models" when IsGet(request):
                    await WriteJsonAsync(response, 200, new
                    {
                        @object = "list",
                        data = _service.ListModels(call.AppId),
                    }).ConfigureAwait(false);
                    return;

                case "/v1/chat/completions" when IsPost(request):
                    call.ShouldAudit = true;
                    await HandleModelCallAsync(
                        request,
                        response,
                        call,
                        path,
                        "chat/completions",
                        ModelHostConstants.CapabilityChat).ConfigureAwait(false);
                    return;

                case "/v1/embeddings" when IsPost(request):
                    call.ShouldAudit = true;
                    await HandleModelCallAsync(
                        request,
                        response,
                        call,
                        path,
                        "embeddings",
                        ModelHostConstants.CapabilityEmbedding).ConfigureAwait(false);
                    return;

                case "/v1/audio/transcriptions" when IsPost(request):
                    call.ShouldAudit = true;
                    await HandleAsrAsync(request, response, call).ConfigureAwait(false);
                    return;

                case "/v1/audio/speech" when IsPost(request):
                    call.ShouldAudit = true;
                    await HandleSpeechAsync(request, response, call).ConfigureAwait(false);
                    return;

                case "/v1/ext/rerank" when IsPost(request):
                    call.ShouldAudit = true;
                    await HandleRerankAsync(request, response, call).ConfigureAwait(false);
                    return;

                case "/v1/ext/asr/stream" when IsPost(request):
                    call.ShouldAudit = true;
                    await HandleAsrStreamAsync(request, response, call).ConfigureAwait(false);
                    return;

                case "/v1/ext/jobs" when IsPost(request):
                    await HandleCreateJobAsync(request, response, call).ConfigureAwait(false);
                    return;

                case var _ when path.StartsWith("/v1/ext/jobs/", StringComparison.Ordinal):
                    await HandleJobRequestAsync(request, response, call, path).ConfigureAwait(false);
                    return;

                default:
                    throw new ModelHostException(ModelHostErrorCodes.BadRequest, $"未知路径：{path}", 404);
            }
        }
        catch (ModelHostException ex)
        {
            call.ErrorCode = ex.Code;
            await TryWriteErrorAsync(response, ex.StatusCode, ex.Code, ex.Message).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            call.ErrorCode = ModelHostErrorCodes.BadRequest;
            await TryWriteErrorAsync(response, 400, call.ErrorCode, "JSON 不合法。").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            call.ErrorCode = ModelHostErrorCodes.Timeout;
            await TryWriteErrorAsync(response, 504, call.ErrorCode, "请求已取消或超时。").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            call.ErrorCode = ModelHostErrorCodes.BackendError;
            _log?.Invoke($"处理 {path} 失败：requestId={call.RequestId} error={ex.GetType().Name}");
            await TryWriteErrorAsync(response, 500, call.ErrorCode, "ModelHost 内部错误。").ConfigureAwait(false);
        }
        finally
        {
            stopwatch.Stop();
            if (call.ShouldAudit && !string.IsNullOrEmpty(call.AppId))
            {
                try
                {
                    _service.RecordAudit(new AuditRecord(
                        call.RequestId,
                        call.AppId!,
                        call.AliasId,
                        call.Backend,
                        call.UpstreamModel,
                        call.IsCloud,
                        call.Consent,
                        call.ErrorCode is null ? "ok" : "error",
                        call.ErrorCode,
                        call.PromptTokens,
                        call.CompletionTokens,
                        call.TotalTokens,
                        call.AudioSeconds,
                        null,
                        call.BytesIn,
                        call.BytesOut,
                        stopwatch.ElapsedMilliseconds,
                        call.StartedAt));
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"写审计失败：requestId={call.RequestId} error={ex.GetType().Name}");
                }
            }
        }
    }

    private async Task HandleModelCallAsync(
        HttpListenerRequest request,
        HttpListenerResponse response,
        CallContext call,
        string path,
        string upstreamEndpoint,
        string requiredCapability)
    {
        var body = await ReadBodyAsync(request).ConfigureAwait(false);
        call.BytesIn = body.Length;

        var root = JsonNode.Parse(body) as JsonObject
            ?? throw ModelHostException.BadRequest("请求体必须是 JSON 对象。");
        var modelNode = root["model"];
        var modelId = modelNode is JsonValue modelValue && modelValue.TryGetValue<string>(out var text) ? text : null;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw ModelHostException.BadRequest("缺少 model 字段或类型错误。");
        }

        call.AliasId = modelId;
        var stream = false;
        if (root["stream"] is JsonNode streamNode)
        {
            if (streamNode is not JsonValue streamValue || !streamValue.TryGetValue<bool>(out stream))
            {
                throw ModelHostException.BadRequest("stream 必须是布尔值。");
            }
        }

        call.Consent = string.Equals(
            request.Headers[ModelHostConstants.CloudConsentHeader]?.Trim(),
            ModelHostConstants.CloudConsentConfirmed,
            StringComparison.OrdinalIgnoreCase);

        var alias = _service.ResolveAlias(call.AppId!, modelId, requiredCapability);
        call.Backend = alias.Backend;
        call.IsCloud = string.Equals(alias.Backend, ModelHostConstants.BackendCloud, StringComparison.Ordinal);
        call.UpstreamModel = call.IsCloud
            ? alias.UpstreamModel ?? alias.Id
            : Path.GetFileName(alias.LocalModelPath) ?? alias.Id;

        if (call.IsCloud && !call.Consent)
        {
            throw ModelHostException.ConsentRequired("调用云端别名需要显式确认头 X-SDemo-Cloud-Consent: confirmed。");
        }

        root["model"] = call.IsCloud ? alias.UpstreamModel : alias.Id;
        var upstreamBody = Encoding.UTF8.GetBytes(root.ToJsonString());

        using var streamCts = new CancellationTokenSource();
        await using var backendResponse = await InvokeBackendAsync(
            alias,
            call.AppId!,
            upstreamEndpoint,
            upstreamBody,
            stream,
            requiredCapability,
            streamCts.Token).ConfigureAwait(false);

        if (stream)
        {
            response.StatusCode = backendResponse.StatusCode;
            response.ContentType = backendResponse.ContentType;
            response.SendChunked = true;
            response.Headers["Cache-Control"] = "no-cache";
            var source = backendResponse.Stream
                ?? throw ModelHostException.BackendError("流式后端未返回响应流。");
            var buffer = new byte[32 * 1024];
            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    await response.OutputStream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                    await response.OutputStream.FlushAsync().ConfigureAwait(false);
                    call.BytesOut += read;
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
            {
                streamCts.Cancel();
                _log?.Invoke($"流式转发中断：path={path}");
            }
            finally
            {
                try
                {
                    response.Close();
                }
                catch (Exception)
                {
                }
            }
        }
        else
        {
            var bytes = backendResponse.Buffer ?? Array.Empty<byte>();
            call.BytesOut = bytes.Length;
            ParseUsage(bytes, call);
            response.StatusCode = backendResponse.StatusCode;
            response.ContentType = backendResponse.ContentType;
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            response.Close();
        }
    }

    private Task<BackendResponse> InvokeBackendAsync(
        AliasRecord alias,
        string appId,
        string endpoint,
        byte[] requestBody,
        bool stream,
        string capability,
        CancellationToken cancellationToken)
    {
        if (string.Equals(alias.Backend, ModelHostConstants.BackendCloud, StringComparison.Ordinal))
        {
            return _cloudBackend.InvokeAsync(alias, endpoint, requestBody, stream, cancellationToken);
        }

        var priority = LocalRequestScheduler.PriorityFor(capability);
        return _scheduler.RunAsync(
            alias.Id,
            appId,
            priority,
            token => _localBackend.InvokeAsync(alias, endpoint, requestBody, stream, token),
            cancellationToken);
    }

    private async Task HandleSpeechAsync(HttpListenerRequest request, HttpListenerResponse response, CallContext call)
    {
        var body = await ReadBodyAsync(request).ConfigureAwait(false);
        call.BytesIn = body.Length;
        var root = JsonNode.Parse(body) as JsonObject
            ?? throw ModelHostException.BadRequest("请求体必须是 JSON 对象。");
        var modelId = ReadString(root, "model");
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw ModelHostException.BadRequest("缺少 model 字段。");
        }

        var input = ReadString(root, "input");
        if (string.IsNullOrWhiteSpace(input))
        {
            throw ModelHostException.BadRequest("缺少 input 字段。");
        }

        call.AliasId = modelId;
        call.Consent = string.Equals(
            request.Headers[ModelHostConstants.CloudConsentHeader]?.Trim(),
            ModelHostConstants.CloudConsentConfirmed,
            StringComparison.OrdinalIgnoreCase);
        var alias = _service.ResolveAlias(call.AppId!, modelId, ModelHostConstants.CapabilitySpeech);
        call.Backend = alias.Backend;
        call.IsCloud = string.Equals(alias.Backend, ModelHostConstants.BackendCloud, StringComparison.Ordinal);
        call.UpstreamModel = call.IsCloud
            ? alias.UpstreamModel ?? alias.Id
            : Path.GetFileName(alias.LocalModelPath) ?? alias.Id;
        if (!call.IsCloud)
        {
            var responseFormat = (ReadString(root, "response_format") ?? "wav").Trim().ToLowerInvariant();
            if (responseFormat != "wav")
            {
                throw ModelHostException.Unsupported("本地 TTS 当前仅支持 response_format=wav。");
            }

            if (input.Length > 4096)
            {
                throw ModelHostException.BadRequest("TTS input 过长（上限 4096 字符）。");
            }

            var wav = await LocalTtsRunner.GenerateAsync(alias, input!, ReadString(root, "voice"), CancellationToken.None)
                .ConfigureAwait(false);
            call.BytesOut = wav.Length;
            response.StatusCode = 200;
            response.ContentType = "audio/wav";
            response.ContentLength64 = wav.Length;
            await response.OutputStream.WriteAsync(wav).ConfigureAwait(false);
            response.Close();
            return;
        }

        if (!call.Consent)
        {
            throw ModelHostException.ConsentRequired("调用云端别名需要显式确认头 X-SDemo-Cloud-Consent: confirmed。");
        }

        root["model"] = alias.UpstreamModel;
        var upstreamBody = Encoding.UTF8.GetBytes(root.ToJsonString());
        await using var backendResponse = await InvokeBackendAsync(
            alias,
            call.AppId!,
            "audio/speech",
            upstreamBody,
            stream: false,
            ModelHostConstants.CapabilitySpeech,
            CancellationToken.None).ConfigureAwait(false);
        var bytes = backendResponse.Buffer ?? [];
        call.BytesOut = bytes.Length;
        response.StatusCode = 200;
        response.ContentType = string.IsNullOrWhiteSpace(backendResponse.ContentType)
            ? "audio/mpeg"
            : backendResponse.ContentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private async Task HandleRerankAsync(HttpListenerRequest request, HttpListenerResponse response, CallContext call)
    {
        var body = await ReadBodyAsync(request).ConfigureAwait(false);
        call.BytesIn = body.Length;

        var root = JsonNode.Parse(body) as JsonObject
            ?? throw ModelHostException.BadRequest("请求体必须是 JSON 对象。");
        var modelId = ReadString(root, "model");
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw ModelHostException.BadRequest("缺少 model 字段。");
        }

        call.AliasId = modelId;
        var query = ReadString(root, "query");
        if (string.IsNullOrWhiteSpace(query))
        {
            throw ModelHostException.BadRequest("缺少 query 字段。");
        }

        if (root["documents"] is not JsonArray documentArray)
        {
            throw ModelHostException.BadRequest("documents 必须是字符串数组。");
        }

        if (documentArray.Count > MaxRerankDocuments)
        {
            throw ModelHostException.PayloadTooLarge($"documents 超过上限（{MaxRerankDocuments}）。");
        }

        var documents = new List<string>(documentArray.Count);
        foreach (var node in documentArray)
        {
            var text = node is JsonValue value && value.TryGetValue<string>(out var item) ? item : null;
            if (text is null)
            {
                throw ModelHostException.BadRequest("documents 必须是字符串数组。");
            }

            documents.Add(text);
        }

        var topN = 0;
        if (root["top_n"] is JsonNode topNode)
        {
            if (topNode is not JsonValue topValue || !topValue.TryGetValue<int>(out topN) || topN <= 0)
            {
                throw ModelHostException.BadRequest("top_n 必须是正整数。");
            }
        }

        var returnDocuments = false;
        if (root["return_documents"] is JsonNode returnNode)
        {
            if (returnNode is not JsonValue returnValue || !returnValue.TryGetValue<bool>(out returnDocuments))
            {
                throw ModelHostException.BadRequest("return_documents 必须是布尔值。");
            }
        }

        call.Consent = string.Equals(
            request.Headers[ModelHostConstants.CloudConsentHeader]?.Trim(),
            ModelHostConstants.CloudConsentConfirmed,
            StringComparison.OrdinalIgnoreCase);
        var alias = _service.ResolveAlias(call.AppId!, modelId, ModelHostConstants.CapabilityRerank);
        call.Backend = alias.Backend;
        call.IsCloud = string.Equals(alias.Backend, ModelHostConstants.BackendCloud, StringComparison.Ordinal);
        call.UpstreamModel = call.IsCloud
            ? alias.UpstreamModel ?? alias.Id
            : Path.GetFileName(alias.LocalModelPath) ?? alias.Id;
        if (call.IsCloud && !call.Consent)
        {
            throw ModelHostException.ConsentRequired("调用云端别名需要显式确认头 X-SDemo-Cloud-Consent: confirmed。");
        }

        root["model"] = call.IsCloud ? alias.UpstreamModel : alias.Id;
        var upstreamBody = Encoding.UTF8.GetBytes(root.ToJsonString());

        await using var backendResponse = await InvokeBackendAsync(
            alias,
            call.AppId!,
            "rerank",
            upstreamBody,
            stream: false,
            ModelHostConstants.CapabilityRerank,
            CancellationToken.None).ConfigureAwait(false);
        var bytes = backendResponse.Buffer ?? Array.Empty<byte>();
        ParseUsage(bytes, call);

        JsonArray normalizedResults;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
            {
                throw ModelHostException.BackendError("重排后端响应缺少 results。");
            }

            var scored = new List<(int Index, double Score)>();
            foreach (var item in results.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("index", out var indexElement)
                    || !indexElement.TryGetInt32(out var index)
                    || index < 0
                    || index >= documents.Count
                    || !item.TryGetProperty("relevance_score", out var scoreElement)
                    || !scoreElement.TryGetDouble(out var score))
                {
                    continue;
                }

                scored.Add((index, score));
            }

            scored.Sort(static (left, right) =>
            {
                var byScore = right.Score.CompareTo(left.Score);
                return byScore != 0 ? byScore : left.Index.CompareTo(right.Index);
            });

            if (topN > 0 && scored.Count > topN)
            {
                scored = scored.Take(topN).ToList();
            }

            normalizedResults = new JsonArray();
            foreach (var (index, score) in scored)
            {
                var item = new JsonObject
                {
                    ["index"] = index,
                    ["relevance_score"] = score,
                };
                if (returnDocuments)
                {
                    item["document"] = new JsonObject { ["text"] = documents[index] };
                }

                normalizedResults.Add(item);
            }
        }
        catch (JsonException)
        {
            throw ModelHostException.BackendError("重排后端响应不是合法 JSON。");
        }

        var payload = new JsonObject { ["results"] = normalizedResults };
        if (call.TotalTokens is not null || call.PromptTokens is not null)
        {
            payload["usage"] = new JsonObject
            {
                ["total_tokens"] = call.TotalTokens ?? call.PromptTokens,
            };
        }

        var responseBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        call.BytesOut = responseBytes.Length;
        response.StatusCode = 200;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = responseBytes.Length;
        await response.OutputStream.WriteAsync(responseBytes).ConfigureAwait(false);
        response.Close();
    }

    private async Task HandleAsrAsync(HttpListenerRequest request, HttpListenerResponse response, CallContext call)
    {
        var body = await ReadBodyAsync(request, ModelHostConstants.MaxAudioRequestBytes).ConfigureAwait(false);
        call.BytesIn = body.Length;
        var parts = MultipartFormParser.Parse(body, request.ContentType);

        string? Field(string name)
        {
            var part = parts.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
            return part is null ? null : Encoding.UTF8.GetString(part.Data).Trim();
        }

        var modelId = Field("model");
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw ModelHostException.BadRequest("缺少 model 字段。");
        }

        var filePart = parts.FirstOrDefault(item =>
            string.Equals(item.Name, "file", StringComparison.Ordinal) && item.Data.Length > 0);
        if (filePart is null)
        {
            throw ModelHostException.BadRequest("缺少 file 字段。");
        }

        call.AliasId = modelId;
        call.Consent = string.Equals(
            request.Headers[ModelHostConstants.CloudConsentHeader]?.Trim(),
            ModelHostConstants.CloudConsentConfirmed,
            StringComparison.OrdinalIgnoreCase);
        var alias = _service.ResolveAlias(call.AppId!, modelId, ModelHostConstants.CapabilityAsr);
        call.Backend = alias.Backend;
        call.IsCloud = string.Equals(alias.Backend, ModelHostConstants.BackendCloud, StringComparison.Ordinal);
        call.UpstreamModel = call.IsCloud
            ? alias.UpstreamModel ?? alias.Id
            : Path.GetFileName(alias.LocalModelPath) ?? alias.Id;
        var wav = WavFormat.Parse(filePart.Data);
        call.AudioSeconds = Math.Round(wav.DurationSeconds, 3);
        var prompt = Field("prompt");
        var language = Field("language");
        var responseFormat = (Field("response_format") ?? "json").Trim().ToLowerInvariant();

        if (call.IsCloud)
        {
            if (!call.Consent)
            {
                throw ModelHostException.ConsentRequired("调用云端别名需要显式确认头 X-SDemo-Cloud-Consent: confirmed。");
            }

            await HandleCloudAsrAsync(response, call, alias, filePart, wav, language, prompt, responseFormat).ConfigureAwait(false);
            return;
        }

        var audioBase64 = Convert.ToBase64String(filePart.Data);
        var chatPayload = new JsonObject
        {
            ["model"] = alias.Id,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = prompt ?? string.Empty },
                        new JsonObject
                        {
                            ["type"] = "input_audio",
                            ["input_audio"] = new JsonObject
                            {
                                ["data"] = audioBase64,
                                ["format"] = "wav",
                            },
                        },
                    },
                },
            },
            ["stream"] = false,
            ["temperature"] = 0,
        };

        await using var backendResponse = await InvokeBackendAsync(
            alias,
            call.AppId!,
            "chat/completions",
            Encoding.UTF8.GetBytes(chatPayload.ToJsonString()),
            stream: false,
            ModelHostConstants.CapabilityAsr,
            CancellationToken.None).ConfigureAwait(false);
        var upstreamBytes = backendResponse.Buffer ?? Array.Empty<byte>();
        ParseUsage(upstreamBytes, call);

        string content;
        string? reasoningContent = null;
        try
        {
            using var document = JsonDocument.Parse(upstreamBytes);
            var message = document.RootElement.GetProperty("choices")[0].GetProperty("message");
            content = message.TryGetProperty("content", out var contentElement) ? contentElement.GetString() ?? string.Empty : string.Empty;
            if (message.TryGetProperty("reasoning_content", out var reasoningElement))
            {
                reasoningContent = reasoningElement.GetString();
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
        {
            throw ModelHostException.BackendError("音频转写后端响应格式不合法。");
        }

        var (text, detectedLanguage) = AsrTextParser.Parse(content, reasoningContent);
        var resolvedLanguage = AsrTextParser.NormalizeLanguage(detectedLanguage)
                               ?? AsrTextParser.NormalizeLanguage(language)
                               ?? "unknown";

        if (responseFormat == "text")
        {
            var textBytes = Encoding.UTF8.GetBytes(text);
            call.BytesOut = textBytes.Length;
            response.StatusCode = 200;
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength64 = textBytes.Length;
            await response.OutputStream.WriteAsync(textBytes).ConfigureAwait(false);
            response.Close();
            return;
        }

        if (responseFormat is not ("json" or "verbose_json"))
        {
            throw ModelHostException.Unsupported($"不支持的 response_format：{responseFormat}");
        }

        var payload = new JsonObject { ["text"] = text };
        if (responseFormat == "verbose_json")
        {
            payload["task"] = "transcribe";
            payload["language"] = resolvedLanguage;
            payload["duration"] = Math.Round(wav.DurationSeconds, 3);
            payload["segments"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = 0,
                    ["seek"] = 0,
                    ["start"] = 0.0,
                    ["end"] = Math.Round(wav.DurationSeconds, 3),
                    ["text"] = text,
                },
            };
        }

        var responseBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        call.BytesOut = responseBytes.Length;
        response.StatusCode = 200;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = responseBytes.Length;
        await response.OutputStream.WriteAsync(responseBytes).ConfigureAwait(false);
        response.Close();
    }

    private async Task HandleAsrStreamAsync(HttpListenerRequest request, HttpListenerResponse response, CallContext call)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var firstLine = await reader.ReadLineAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            throw ModelHostException.BadRequest("实时转写流缺少 start 事件。");
        }

        var start = JsonNode.Parse(firstLine) as JsonObject
            ?? throw ModelHostException.BadRequest("start 必须是 JSON 对象。");
        if (!string.Equals(ReadString(start, "type"), "start", StringComparison.Ordinal))
        {
            throw ModelHostException.BadRequest("第一个事件必须是 start。");
        }

        var modelId = ReadString(start, "model");
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw ModelHostException.BadRequest("缺少 model 字段。");
        }

        var sampleRate = ReadInt(start, "sampleRate") ?? 16000;
        var channels = ReadInt(start, "channels") ?? 1;
        var bits = ReadInt(start, "bits") ?? 16;
        if (sampleRate != 16000 || channels != 1 || bits != 16)
        {
            throw ModelHostException.Unsupported("实时转写 PCM 需 16 kHz / 单声道 / 16-bit。");
        }

        call.AliasId = modelId;
        call.Consent = string.Equals(
            request.Headers[ModelHostConstants.CloudConsentHeader]?.Trim(),
            ModelHostConstants.CloudConsentConfirmed,
            StringComparison.OrdinalIgnoreCase);
        var alias = _service.ResolveAlias(call.AppId!, modelId, ModelHostConstants.CapabilityAsr);
        call.Backend = alias.Backend;
        call.IsCloud = string.Equals(alias.Backend, ModelHostConstants.BackendCloud, StringComparison.Ordinal);
        call.UpstreamModel = call.IsCloud
            ? alias.UpstreamModel ?? alias.Id
            : Path.GetFileName(alias.LocalModelPath) ?? alias.Id;
        if (call.IsCloud)
        {
            if (!call.Consent)
            {
                throw ModelHostException.ConsentRequired("调用云端别名需要显式确认头 X-SDemo-Cloud-Consent: confirmed。");
            }

            throw ModelHostException.NotImplemented("云端实时转写尚未实现。");
        }

        var prompt = ReadString(start, "prompt");
        response.StatusCode = 200;
        response.ContentType = "application/x-ndjson; charset=utf-8";
        response.SendChunked = true;
        response.Headers["Cache-Control"] = "no-cache";

        async Task EmitAsync(JsonObject payload)
        {
            var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString() + "\n");
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            await response.OutputStream.FlushAsync().ConfigureAwait(false);
            call.BytesOut += bytes.Length;
        }

        await EmitAsync(new JsonObject
        {
            ["type"] = "ready",
            ["model"] = alias.Id,
            ["protocolVersion"] = ModelHostConstants.ProtocolVersion,
        }).ConfigureAwait(false);

        var channel = Channel.CreateUnbounded<StreamItem>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        using var cts = new CancellationTokenSource();
        var processor = new StreamingAsrProcessor(
            alias,
            prompt,
            (pcm, p, ct) => TranscribePcmAsync(alias, call.AppId!, pcm, p, ct),
            EmitAsync);

        var worker = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in channel.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
                {
                    if (item.End)
                    {
                        await processor.FinishAsync(cts.Token).ConfigureAwait(false);
                        return;
                    }

                    if (item.Pcm is not null)
                    {
                        call.BytesIn += item.Pcm.Length;
                        await processor.AppendAudioAsync(item.Pcm, cts.Token).ConfigureAwait(false);
                    }
                }

                await processor.FinishAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log?.Invoke($"实时转写 worker 失败：error={ex.GetType().Name}");
                try
                {
                    await EmitAsync(new JsonObject
                    {
                        ["type"] = "error",
                        ["code"] = ModelHostErrorCodes.BackendError,
                        ["message"] = "实时转写内部错误。",
                    }).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
        }, CancellationToken.None);

        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonObject? item;
                try
                {
                    item = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    await EmitAsync(new JsonObject { ["type"] = "error", ["code"] = ModelHostErrorCodes.BadRequest, ["message"] = "NDJSON 行不合法。" })
                        .ConfigureAwait(false);
                    break;
                }

                if (item is null)
                {
                    await EmitAsync(new JsonObject { ["type"] = "error", ["code"] = ModelHostErrorCodes.BadRequest, ["message"] = "事件必须是 JSON 对象。" })
                        .ConfigureAwait(false);
                    break;
                }

                var type = ReadString(item, "type");
                if (type == "end")
                {
                    channel.Writer.TryWrite(StreamItem.Finished);
                    break;
                }

                if (type != "audio")
                {
                    await EmitAsync(new JsonObject { ["type"] = "error", ["code"] = ModelHostErrorCodes.BadRequest, ["message"] = $"未知事件类型：{type}" })
                        .ConfigureAwait(false);
                    break;
                }

                var pcmBase64 = ReadString(item, "pcm");
                byte[] pcm;
                try
                {
                    pcm = pcmBase64 is null ? [] : Convert.FromBase64String(pcmBase64);
                }
                catch (FormatException)
                {
                    await EmitAsync(new JsonObject { ["type"] = "error", ["code"] = ModelHostErrorCodes.BadRequest, ["message"] = "pcm 不是合法 base64。" })
                        .ConfigureAwait(false);
                    break;
                }

                channel.Writer.TryWrite(StreamItem.Audio(pcm));
            }
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException)
        {
            cts.Cancel();
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        call.AudioSeconds = Math.Round(processor.TotalMs / 1000.0, 3);
        var (promptTokens, completionTokens, totalTokens) = processor.Tokens;
        if (totalTokens > 0)
        {
            call.PromptTokens = (int)Math.Min(int.MaxValue, promptTokens);
            call.CompletionTokens = (int)Math.Min(int.MaxValue, completionTokens);
            call.TotalTokens = (int)Math.Min(int.MaxValue, totalTokens);
        }

        try
        {
            response.Close();
        }
        catch (Exception)
        {
        }
    }

    private async Task<AsrTranscribeResult> TranscribePcmAsync(
        AliasRecord alias,
        string appId,
        byte[] pcm,
        string? prompt,
        CancellationToken cancellationToken)
    {
        var wav = WavFormat.WrapPcm16kMono(pcm);
        var chatPayload = new JsonObject
        {
            ["model"] = alias.Id,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = prompt ?? string.Empty },
                        new JsonObject
                        {
                            ["type"] = "input_audio",
                            ["input_audio"] = new JsonObject
                            {
                                ["data"] = Convert.ToBase64String(wav),
                                ["format"] = "wav",
                            },
                        },
                    },
                },
            },
            ["stream"] = false,
            ["temperature"] = 0,
        };

        await using var backendResponse = await InvokeBackendAsync(
            alias,
            appId,
            "chat/completions",
            Encoding.UTF8.GetBytes(chatPayload.ToJsonString()),
            stream: false,
            ModelHostConstants.CapabilityAsr,
            cancellationToken).ConfigureAwait(false);
        var bytes = backendResponse.Buffer ?? [];
        string content;
        string? reasoning = null;
        int? promptTokens = null, completionTokens = null, totalTokens = null;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var message = document.RootElement.GetProperty("choices")[0].GetProperty("message");
            content = message.TryGetProperty("content", out var contentElement) ? contentElement.GetString() ?? string.Empty : string.Empty;
            if (message.TryGetProperty("reasoning_content", out var reasoningElement))
            {
                reasoning = reasoningElement.GetString();
            }

            if (document.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                promptTokens = ReadInt(usage, "prompt_tokens");
                completionTokens = ReadInt(usage, "completion_tokens");
                totalTokens = ReadInt(usage, "total_tokens");
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
        {
            throw ModelHostException.BackendError("实时转写后端响应格式不合法。");
        }

        var (text, language) = AsrTextParser.Parse(content, reasoning);
        return new AsrTranscribeResult(text, AsrTextParser.NormalizeLanguage(language), promptTokens, completionTokens, totalTokens);
    }

    private static int? ReadInt(JsonObject root, string name)
    {
        var node = root[name];
        return node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
    }

    private static int? ReadInt(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;
    }

    private sealed record StreamItem(byte[]? Pcm, bool End)
    {
        public static StreamItem Finished { get; } = new(null, true);

        public static StreamItem Audio(byte[] pcm) => new(pcm, false);
    }

    private async Task HandleCloudAsrAsync(
        HttpListenerResponse response,
        CallContext call,
        AliasRecord alias,
        MultipartPart filePart,
        WavInfo wav,
        string? language,
        string? prompt,
        string responseFormat)
    {
        if (responseFormat is not ("json" or "verbose_json" or "text"))
        {
            throw ModelHostException.Unsupported($"不支持的 response_format：{responseFormat}");
        }

        var provider = string.IsNullOrWhiteSpace(alias.ProviderId) ? null : _service.Store.GetProvider(alias.ProviderId!);
        if (provider is null || !provider.Enabled)
        {
            throw ModelHostException.BackendUnavailable("云端 Provider 未配置或已停用。");
        }

        var isVolc = string.Equals(provider.Kind, ModelHostProviderKinds.VolcAsr, StringComparison.OrdinalIgnoreCase);
        var isDeepSeek = string.Equals(provider.Kind, ModelHostProviderKinds.DeepSeekAsr, StringComparison.OrdinalIgnoreCase);
        byte[] bytes;
        if (isVolc)
        {
            if (_cloudBackend is not IVolcAsrInvoker volcInvoker)
            {
                throw ModelHostException.BackendUnavailable("当前云端后端不支持 volc-asr。");
            }

            var (_, pcm) = WavFormat.ExtractPcm16kMono(filePart.Data);
            await using var volcResponse = await volcInvoker.InvokeVolcAsrAsync(
                alias, pcm, wav.DurationSeconds, language, prompt, CancellationToken.None).ConfigureAwait(false);
            bytes = volcResponse.Buffer ?? [];
        }
        else
        {
            if (_cloudBackend is not IMultipartBackendInvoker multipartInvoker)
            {
                throw ModelHostException.BackendUnavailable("当前云端后端不支持 multipart 转发。");
            }

            var boundary = "----sdemoModelHost" + Guid.NewGuid().ToString("N");
            string endpoint;
            byte[] body;
            if (isDeepSeek)
            {
                endpoint = provider.BaseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "tools/asr" : "v1/tools/asr";
                body = MultipartFormWriter.Build(boundary,
                    ("file", filePart.FileName ?? "audio.wav", filePart.ContentType ?? "audio/wav", filePart.Data));
            }
            else
            {
                endpoint = "audio/transcriptions";
                var parts = new List<(string, string?, string?, byte[])>
                {
                    ("file", filePart.FileName ?? "audio.wav", filePart.ContentType ?? "audio/wav", filePart.Data),
                    ("model", null, null, Encoding.UTF8.GetBytes(alias.UpstreamModel ?? alias.Id)),
                    ("response_format", null, null, Encoding.UTF8.GetBytes("verbose_json")),
                };
                if (!string.IsNullOrWhiteSpace(language)) parts.Add(("language", null, null, Encoding.UTF8.GetBytes(language!)));
                if (!string.IsNullOrWhiteSpace(prompt)) parts.Add(("prompt", null, null, Encoding.UTF8.GetBytes(prompt!)));
                body = MultipartFormWriter.Build(boundary, parts.ToArray());
            }

            await using var backendResponse = await multipartInvoker.InvokeMultipartAsync(
                alias,
                endpoint,
                body,
                $"multipart/form-data; boundary={boundary}",
                CancellationToken.None).ConfigureAwait(false);
            bytes = backendResponse.Buffer ?? [];
        }

        call.BytesOut = bytes.Length;
        ParseUsage(bytes, call);

        string text;
        string? detectedLanguage = null;
        double duration = wav.DurationSeconds;
        var segments = new JsonArray();
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            text = root.TryGetProperty("text", out var textElement) ? textElement.GetString() ?? string.Empty : string.Empty;
            if (isDeepSeek)
            {
                if (root.TryGetProperty("duration_ms", out var durationMs) && durationMs.TryGetDouble(out var ms))
                {
                    duration = ms / 1000.0;
                }

                if (!string.IsNullOrWhiteSpace(text))
                {
                    segments.Add(new JsonObject
                    {
                        ["id"] = 0,
                        ["start"] = 0.0,
                        ["end"] = Math.Round(duration, 3),
                        ["text"] = text,
                    });
                }
            }
            else
            {
                detectedLanguage = root.TryGetProperty("language", out var langElement) ? langElement.GetString() : null;
                if (root.TryGetProperty("duration", out var durationElement) && durationElement.TryGetDouble(out var d))
                {
                    duration = d;
                }

                if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
                {
                    var index = 0;
                    foreach (var seg in segs.EnumerateArray())
                    {
                        if (seg.ValueKind != JsonValueKind.Object) continue;
                        var segText = seg.TryGetProperty("text", out var st) ? st.GetString() ?? string.Empty : string.Empty;
                        var start = seg.TryGetProperty("start", out var s) && s.TryGetDouble(out var sv) ? sv : 0;
                        var end = seg.TryGetProperty("end", out var e) && e.TryGetDouble(out var ev) ? ev : duration;
                        segments.Add(new JsonObject
                        {
                            ["id"] = index++,
                            ["start"] = Math.Round(start, 3),
                            ["end"] = Math.Round(end, 3),
                            ["text"] = segText,
                        });
                    }
                }
            }
        }
        catch (JsonException)
        {
            throw ModelHostException.BackendError("云端转写响应不是合法 JSON。");
        }

        var resolvedLanguage = AsrTextParser.NormalizeLanguage(detectedLanguage)
                               ?? AsrTextParser.NormalizeLanguage(language)
                               ?? "unknown";
        call.AudioSeconds = Math.Round(duration, 3);
        if (responseFormat == "text")
        {
            var textBytes = Encoding.UTF8.GetBytes(text);
            response.StatusCode = 200;
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength64 = textBytes.Length;
            await response.OutputStream.WriteAsync(textBytes).ConfigureAwait(false);
            response.Close();
            return;
        }

        var payload = new JsonObject { ["text"] = text };
        if (responseFormat == "verbose_json")
        {
            payload["task"] = "transcribe";
            payload["language"] = resolvedLanguage;
            payload["duration"] = Math.Round(duration, 3);
            payload["segments"] = segments;
        }

        var responseBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        response.StatusCode = 200;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = responseBytes.Length;
        await response.OutputStream.WriteAsync(responseBytes).ConfigureAwait(false);
        response.Close();
    }

    private static string? ReadString(JsonObject root, string name)
    {
        var node = root[name];
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private sealed class CallContext
    {
        public string RequestId { get; init; } = string.Empty;

        public string StartedAt { get; init; } = string.Empty;

        public string? AppId { get; set; }

        public string? AliasId { get; set; }

        public string? Backend { get; set; }

        public string? UpstreamModel { get; set; }

        public bool IsCloud { get; set; }

        public bool Consent { get; set; }

        public bool ShouldAudit { get; set; }

        public long BytesIn { get; set; }

        public long BytesOut { get; set; }

        public int? PromptTokens { get; set; }

        public int? CompletionTokens { get; set; }

        public int? TotalTokens { get; set; }

        public double? AudioSeconds { get; set; }

        public string? ErrorCode { get; set; }
    }

    private string? Authenticate(HttpListenerRequest request)
    {
        var header = request.Headers[ModelHostConstants.AuthorizationHeader];
        if (string.IsNullOrWhiteSpace(header)
            || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return _service.Authenticate(header["Bearer ".Length..].Trim());
    }

    private static bool IsLoopbackHost(HttpListenerRequest request)
    {
        var host = request.Headers["Host"] ?? request.UserHostName;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        host = host.Trim();
        string name;
        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']');
            name = end > 1 ? host[1..end] : host;
        }
        else
        {
            var colon = host.LastIndexOf(':');
            name = colon > 0 ? host[..colon] : host;
        }

        if (string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(name, out var address) && IPAddress.IsLoopback(address);
    }

    private static bool IsPost(HttpListenerRequest request) =>
        string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);

    private static bool IsGet(HttpListenerRequest request) =>
        string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ReadBodyAsync(HttpListenerRequest request, int maxBytes = ModelHostConstants.MaxRequestBytes)
    {
        if (request.ContentLength64 > maxBytes)
        {
            throw ModelHostException.PayloadTooLarge("请求体超过上限。");
        }

        using var stream = request.InputStream;
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw ModelHostException.PayloadTooLarge("请求体超过上限。");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static void ParseUsage(byte[] bytes, CallContext call)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (usage.TryGetProperty("prompt_tokens", out var prompt) && prompt.TryGetInt32(out var promptValue))
            {
                call.PromptTokens = promptValue;
            }

            if (usage.TryGetProperty("completion_tokens", out var completion) && completion.TryGetInt32(out var completionValue))
            {
                call.CompletionTokens = completionValue;
            }

            if (usage.TryGetProperty("total_tokens", out var total) && total.TryGetInt32(out var totalValue))
            {
                call.TotalTokens = totalValue;
            }
        }
        catch (JsonException)
        {
            // usage 解析失败不影响转发结果。
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int status, object payload)
    {
        var json = ModelHostJson.Serialize(payload);
        await WriteRawAsync(response, status, json, "application/json; charset=utf-8").ConfigureAwait(false);
    }

    private static async Task WriteRawAsync(HttpListenerResponse response, int status, string body, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private static async Task TryWriteErrorAsync(HttpListenerResponse response, int status, string code, string message)
    {
        try
        {
            var envelope = new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["message"] = message,
                    ["type"] = ModelHostException.TypeFor(code),
                    ["param"] = null,
                    ["code"] = code,
                },
            };
            await WriteRawAsync(response, status, envelope.ToJsonString(), "application/json; charset=utf-8").ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 响应已开始（例如流式中途失败）时只能结束连接。
            try
            {
                response.Abort();
            }
            catch (Exception)
            {
            }
        }
    }
}
