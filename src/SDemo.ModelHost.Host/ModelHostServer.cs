using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;

namespace SDemo.ModelHost.Host;

/// <summary>
/// 回环 HTTP 网关（OpenAI 兼容面）。只监听 127.0.0.1，仅接受回环 Host；
/// 除 /v1/health 外全部校验 Bearer per-app token。日志/审计不记正文和 Key。
/// </summary>
public sealed class ModelHostServer : IDisposable
{
    private readonly ModelHostService _service;
    private readonly IBackendInvoker _localBackend;
    private readonly IBackendInvoker _cloudBackend;
    private readonly Action<string>? _log;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    private HttpListener? _listener;
    private Task? _loop;
    private int _stopped;

    public ModelHostServer(
        ModelHostService service,
        IBackendInvoker localBackend,
        IBackendInvoker cloudBackend,
        Action<string>? log = null)
    {
        _service = service;
        _localBackend = localBackend;
        _cloudBackend = cloudBackend;
        _log = log;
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
                case "/v1/audio/speech" when IsPost(request):
                    throw ModelHostException.NotImplemented("该音频能力尚未实现。");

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

        var invoker = call.IsCloud ? _cloudBackend : _localBackend;
        await using var backendResponse = await invoker.InvokeAsync(
            alias,
            upstreamEndpoint,
            upstreamBody,
            stream,
            CancellationToken.None).ConfigureAwait(false);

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

    private static async Task<byte[]> ReadBodyAsync(HttpListenerRequest request)
    {
        if (request.ContentLength64 > ModelHostConstants.MaxRequestBytes)
        {
            throw ModelHostException.PayloadTooLarge("请求体超过上限。");
        }

        using var stream = request.InputStream;
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > ModelHostConstants.MaxRequestBytes)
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
