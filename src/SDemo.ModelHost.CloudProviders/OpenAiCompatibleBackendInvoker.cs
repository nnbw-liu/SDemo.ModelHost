using System.Net.Http.Headers;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;
using SDemo.ModelHost.Storage;

namespace SDemo.ModelHost.CloudProviders;

/// <summary>
/// 云端 OpenAI 兼容 Provider 转发。请求体由 Host 统一解析并把 model 换成 upstreamModel，
/// 这里只负责出站、Bearer Key、超时与错误脱敏；任何日志不记录 Key、请求体或上游错误正文。
/// </summary>
public sealed class OpenAiCompatibleBackendInvoker : IBackendInvoker, IMultipartBackendInvoker, IDisposable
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

    public void Dispose() => _http.Dispose();
}
