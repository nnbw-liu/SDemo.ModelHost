namespace SDemo.ModelHost.Contracts;

/// <summary>
/// 后端调用抽象：本地引擎（llama.cpp 子进程）与云端 OpenAI 兼容 Provider 都实现它。
/// Host 只负责鉴权、ACL、确认头、审计与转发；具体出站/进程管理在实现层。
/// </summary>
public interface IBackendInvoker
{
    Task<BackendResponse> InvokeAsync(
        AliasRecord alias,
        string endpoint,
        byte[] requestBody,
        bool stream,
        CancellationToken cancellationToken);
}

/// <summary>可选能力：云端 Provider 的 multipart 表单转发（当前用于 /v1/audio/transcriptions）。</summary>
public interface IMultipartBackendInvoker
{
    Task<BackendResponse> InvokeMultipartAsync(
        AliasRecord alias,
        string endpoint,
        byte[] multipartBody,
        string contentType,
        CancellationToken cancellationToken);
}

/// <summary>Volc ASR（WebSocket）适配接口：输入 16k 单声道 s16le PCM，返回归一化后的转写 JSON 字节。</summary>
public interface IVolcAsrInvoker
{
    Task<BackendResponse> InvokeVolcAsrAsync(
        AliasRecord alias,
        byte[] pcm16kMono,
        double durationSeconds,
        string? language,
        string? prompt,
        CancellationToken cancellationToken);
}

/// <summary>后端成功响应：非流式给完整字节，流式给可读流（调用方负责 Dispose 释放上游响应）。</summary>
public sealed class BackendResponse : IAsyncDisposable
{
    private readonly Func<ValueTask>? _dispose;

    private BackendResponse(int statusCode, string contentType, byte[]? buffer, Stream? stream, Func<ValueTask>? dispose)
    {
        StatusCode = statusCode;
        ContentType = contentType;
        Buffer = buffer;
        Stream = stream;
        _dispose = dispose;
    }

    public int StatusCode { get; }

    public string ContentType { get; }

    public byte[]? Buffer { get; }

    public Stream? Stream { get; }

    public static BackendResponse FromBytes(byte[] body, string contentType = "application/json; charset=utf-8", int statusCode = 200) =>
        new(statusCode, contentType, body, null, null);

    public static BackendResponse FromStream(Stream stream, string contentType, Func<ValueTask> dispose, int statusCode = 200) =>
        new(statusCode, contentType, null, stream, dispose);

    public async ValueTask DisposeAsync()
    {
        if (_dispose is not null)
        {
            await _dispose().ConfigureAwait(false);
        }
    }
}
