using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Host;

public sealed partial class ModelHostServer
{
    private const int MaxJobUploadBytes = 256 * 1024 * 1024;
    private const int JobRetentionHours = 24;

    private readonly Channel<string> _jobQueue;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _jobCancellations = new(StringComparer.Ordinal);
    private CancellationTokenSource? _jobCts;
    private Task? _jobWorker;

    private void StartJobWorker()
    {
        var now = NowIso();
        var recovered = _service.Store.FailInterruptedJobs(now, AddHoursIso(now, JobRetentionHours));
        if (recovered > 0)
        {
            _log?.Invoke($"启动时把 {recovered} 个未完成 job 标记为 failed。");
        }

        PurgeExpiredJobs();
        _jobCts = new CancellationTokenSource();
        var token = _jobCts.Token;
        _jobWorker = Task.Run(async () =>
        {
            try
            {
                await foreach (var id in _jobQueue.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    await ProcessJobAsync(id, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void StopJobWorker()
    {
        _jobQueue.Writer.TryComplete();
        try { _jobCts?.Cancel(); } catch { }
        foreach (var cts in _jobCancellations.Values)
        {
            try { cts.Cancel(); } catch { }
        }

        try { _jobWorker?.Wait(TimeSpan.FromSeconds(3)); } catch { }
        _jobCts?.Dispose();
        _jobCts = null;
    }

    private async Task HandleCreateJobAsync(HttpListenerRequest request, HttpListenerResponse response, CallContext call)
    {
        PurgeExpiredJobs();
        var idemKey = request.Headers["Idempotency-Key"]?.Trim();
        if (!string.IsNullOrEmpty(idemKey) && idemKey.Length > 200)
        {
            throw ModelHostException.BadRequest("Idempotency-Key 过长。");
        }

        if (!string.IsNullOrEmpty(idemKey))
        {
            var existing = _service.Store.FindJobByIdempotency(call.AppId!, idemKey);
            if (existing is not null)
            {
                await WriteJobJsonAsync(response, 200, existing).ConfigureAwait(false);
                return;
            }
        }

        var contentType = request.ContentType ?? string.Empty;
        JobRecord job;
        if (contentType.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            job = await CreateAudioJobAsync(request, call, idemKey).ConfigureAwait(false);
        }
        else
        {
            job = await CreateChatJobAsync(request, call, idemKey).ConfigureAwait(false);
        }

        _service.Store.InsertJob(job);
        _jobQueue.Writer.TryWrite(job.Id);
        await WriteJobJsonAsync(response, 202, job).ConfigureAwait(false);
    }

    private async Task<JobRecord> CreateAudioJobAsync(HttpListenerRequest request, CallContext call, string? idemKey)
    {
        var body = await ReadBodyAsync(request, MaxJobUploadBytes).ConfigureAwait(false);
        var parts = MultipartFormParser.Parse(body, request.ContentType);
        string? Field(string name) => parts.FirstOrDefault(p => p.Name == name) is { } part
            ? Encoding.UTF8.GetString(part.Data).Trim()
            : null;

        var kind = Field("kind");
        if (!string.IsNullOrWhiteSpace(kind) && kind != ModelHostJobKinds.AudioTranscription)
        {
            throw ModelHostException.BadRequest($"kind 不支持：{kind}");
        }

        var modelId = Field("model");
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw ModelHostException.BadRequest("缺少 model 字段。");
        }

        var file = parts.FirstOrDefault(p => p.Name == "file" && p.Data.Length > 0)
            ?? throw ModelHostException.BadRequest("缺少 file 字段。");
        var (info, _) = WavFormat.ExtractPcm16kMono(file.Data);
        var consent = string.Equals(
            request.Headers[ModelHostConstants.CloudConsentHeader]?.Trim(),
            ModelHostConstants.CloudConsentConfirmed,
            StringComparison.OrdinalIgnoreCase);
        var alias = _service.ResolveAlias(call.AppId!, modelId, ModelHostConstants.CapabilityAsr);
        var isCloud = string.Equals(alias.Backend, ModelHostConstants.BackendCloud, StringComparison.Ordinal);
        if (isCloud)
        {
            if (!consent) throw ModelHostException.ConsentRequired("调用云端别名需要显式确认头 X-SDemo-Cloud-Consent: confirmed。");
            throw ModelHostException.NotImplemented("云端异步转写尚未实现。");
        }

        var id = Guid.CreateVersion7().ToString("D");
        var inputPath = Path.Combine(_jobsDirectory, id + ".input.wav");
        await File.WriteAllBytesAsync(inputPath, file.Data).ConfigureAwait(false);
        var metaPath = Path.Combine(_jobsDirectory, id + ".meta.json");
        var meta = new JsonObject { ["language"] = Field("language"), ["prompt"] = Field("prompt") };
        await File.WriteAllTextAsync(metaPath, meta.ToJsonString()).ConfigureAwait(false);

        var now = NowIso();
        return new JobRecord(
            id, call.AppId!, ModelHostJobKinds.AudioTranscription, alias.Id, ModelHostJobStatuses.Queued,
            0, null, null, inputPath, null, idemKey, false, consent,
            Path.GetFileName(alias.LocalModelPath) ?? alias.Id,
            null, null, null, Math.Round(info.DurationSeconds, 3), 0, now, now, null);
    }

    private async Task<JobRecord> CreateChatJobAsync(HttpListenerRequest request, CallContext call, string? idemKey)
    {
        var body = await ReadBodyAsync(request, MaxJobUploadBytes).ConfigureAwait(false);
        var root = JsonNode.Parse(body) as JsonObject
            ?? throw ModelHostException.BadRequest("请求体必须是 JSON 对象。");
        var kind = ReadString(root, "kind");
        if (!string.Equals(kind, ModelHostJobKinds.ChatCompletions, StringComparison.Ordinal))
        {
            throw ModelHostException.BadRequest($"kind 不支持：{kind}");
        }

        var modelId = ReadString(root, "model");
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw ModelHostException.BadRequest("缺少 model 字段。");
        }

        if (root["request"] is not JsonObject inner)
        {
            throw ModelHostException.BadRequest("缺少 request 对象。");
        }

        if (inner["stream"] is JsonValue streamValue && streamValue.TryGetValue<bool>(out var stream) && stream)
        {
            throw ModelHostException.Unsupported("异步 chat 任务不支持 stream=true。");
        }

        var consent = string.Equals(
            request.Headers[ModelHostConstants.CloudConsentHeader]?.Trim(),
            ModelHostConstants.CloudConsentConfirmed,
            StringComparison.OrdinalIgnoreCase);
        var alias = _service.ResolveAlias(call.AppId!, modelId, ModelHostConstants.CapabilityChat);
        var isCloud = string.Equals(alias.Backend, ModelHostConstants.BackendCloud, StringComparison.Ordinal);
        if (isCloud && !consent)
        {
            throw ModelHostException.ConsentRequired("调用云端别名需要显式确认头 X-SDemo-Cloud-Consent: confirmed。");
        }

        inner["model"] = isCloud ? alias.UpstreamModel : alias.Id;
        var id = Guid.CreateVersion7().ToString("D");
        var inputPath = Path.Combine(_jobsDirectory, id + ".input.json");
        await File.WriteAllTextAsync(inputPath, inner.ToJsonString()).ConfigureAwait(false);
        var now = NowIso();
        return new JobRecord(
            id, call.AppId!, ModelHostJobKinds.ChatCompletions, alias.Id, ModelHostJobStatuses.Queued,
            0, null, null, inputPath, null, idemKey, isCloud, consent,
            isCloud ? alias.UpstreamModel ?? alias.Id : Path.GetFileName(alias.LocalModelPath) ?? alias.Id,
            null, null, null, null, 0, now, now, null);
    }

    private async Task HandleJobRequestAsync(
        HttpListenerRequest request,
        HttpListenerResponse response,
        CallContext call,
        string path)
    {
        var rest = path["/v1/ext/jobs/".Length..].Trim('/');
        var isCancel = rest.EndsWith("/cancel", StringComparison.Ordinal);
        var id = isCancel ? rest[..^"/cancel".Length] : rest;
        if (string.IsNullOrWhiteSpace(id) || id.Contains('/'))
        {
            throw new ModelHostException(ModelHostErrorCodes.JobNotFound, "任务不存在。", 404);
        }

        var job = _service.Store.GetJob(id);
        if (job is null || !string.Equals(job.AppId, call.AppId, StringComparison.Ordinal))
        {
            throw new ModelHostException(ModelHostErrorCodes.JobNotFound, "任务不存在。", 404);
        }

        if (!isCancel)
        {
            if (!IsGet(request))
            {
                throw ModelHostException.BadRequest("不支持的方法。");
            }

            await WriteJobJsonAsync(response, 200, job).ConfigureAwait(false);
            return;
        }

        if (!IsPost(request))
        {
            throw ModelHostException.BadRequest("取消任务必须使用 POST。");
        }

        if (!ModelHostJobStatuses.IsTerminal(job.Status))
        {
            var now = NowIso();
            job = job with
            {
                Status = ModelHostJobStatuses.Cancelled,
                UpdatedAt = now,
                ExpiresAt = AddHoursIso(now, JobRetentionHours),
            };
            _service.Store.UpdateJob(job);
            if (_jobCancellations.TryGetValue(id, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }

        await WriteJobJsonAsync(response, 200, job).ConfigureAwait(false);
    }

    private async Task WriteJobJsonAsync(HttpListenerResponse response, int status, JobRecord job)
    {
        var payload = new JsonObject
        {
            ["id"] = job.Id,
            ["status"] = job.Status,
            ["createdAt"] = job.CreatedAt,
            ["updatedAt"] = job.UpdatedAt,
        };
        if (job.Progress is not null) payload["progress"] = Math.Round(Math.Clamp(job.Progress.Value, 0, 1), 4);
        if (job.AliasId.Length > 0) payload["model"] = job.AliasId;
        if (job.Kind.Length > 0) payload["kind"] = job.Kind;
        if (!string.IsNullOrWhiteSpace(job.ResultPath) && File.Exists(job.ResultPath))
        {
            try
            {
                payload["result"] = JsonNode.Parse(await File.ReadAllTextAsync(job.ResultPath).ConfigureAwait(false));
            }
            catch (JsonException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(job.ErrorCode))
        {
            payload["error"] = new JsonObject
            {
                ["message"] = job.ErrorMessage ?? "任务失败。",
                ["type"] = ModelHostException.TypeFor(job.ErrorCode!),
                ["param"] = null,
                ["code"] = job.ErrorCode,
            };
        }

        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private async Task ProcessJobAsync(string id, CancellationToken shutdownToken)
    {
        var job = _service.Store.GetJob(id);
        if (job is null || job.Status != ModelHostJobStatuses.Queued)
        {
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        _jobCancellations[id] = cts;
        var ct = cts.Token;
        var backend = job.IsCloud ? ModelHostConstants.BackendCloud : ModelHostConstants.BackendLocal;
        long bytesIn = 0;
        long bytesOut = 0;
        int? promptTokens = null, completionTokens = null, totalTokens = null;
        double? audioSeconds = job.AudioSeconds;

        try
        {
            job = job with { Status = ModelHostJobStatuses.Running, Progress = 0.01, UpdatedAt = NowIso() };
            _service.Store.UpdateJob(job);

            JsonObject result;
            if (job.Kind == ModelHostJobKinds.AudioTranscription)
            {
                result = await RunAudioJobAsync(job, ct, (progress, p, c, t) =>
                {
                    promptTokens = p; completionTokens = c; totalTokens = t;
                    var updated = _service.Store.GetJob(id);
                    if (updated is not null && !ModelHostJobStatuses.IsTerminal(updated.Status))
                    {
                        _service.Store.UpdateJob(updated with { Progress = progress, UpdatedAt = NowIso() });
                    }
                }).ConfigureAwait(false);
            }
            else
            {
                (result, bytesIn, bytesOut, promptTokens, completionTokens, totalTokens) =
                    await RunChatJobAsync(job, ct).ConfigureAwait(false);
            }

            var resultPath = Path.Combine(_jobsDirectory, id + ".result.json");
            var tempResult = resultPath + ".tmp";
            await File.WriteAllTextAsync(tempResult, result.ToJsonString(), CancellationToken.None).ConfigureAwait(false);
            File.Move(tempResult, resultPath, overwrite: true);
            bytesOut = new FileInfo(resultPath).Length;
            var now = NowIso();
            job = job with
            {
                Status = ModelHostJobStatuses.Succeeded,
                Progress = 1,
                ResultPath = resultPath,
                UpdatedAt = now,
                ExpiresAt = AddHoursIso(now, JobRetentionHours),
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                TotalTokens = totalTokens,
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
            _service.Store.UpdateJob(job);
            RecordJobAudit(job, backend, "ok", null, promptTokens, completionTokens, totalTokens, audioSeconds, bytesIn, bytesOut, stopwatch.ElapsedMilliseconds, startedAt);
        }
        catch (OperationCanceledException)
        {
            var now = NowIso();
            job = job with { Status = ModelHostJobStatuses.Cancelled, UpdatedAt = now, ExpiresAt = AddHoursIso(now, JobRetentionHours), DurationMs = stopwatch.ElapsedMilliseconds };
            _service.Store.UpdateJob(job);
            RecordJobAudit(job, backend, "cancelled", null, promptTokens, completionTokens, totalTokens, audioSeconds, bytesIn, bytesOut, stopwatch.ElapsedMilliseconds, startedAt);
        }
        catch (ModelHostException ex)
        {
            FailJob(job, backend, ex.Code, ex.Message, promptTokens, completionTokens, totalTokens, audioSeconds, bytesIn, bytesOut, stopwatch, startedAt);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"job {id} 失败：{ex.GetType().Name}");
            FailJob(job, backend, ModelHostErrorCodes.BackendError, "异步任务执行失败。", promptTokens, completionTokens, totalTokens, audioSeconds, bytesIn, bytesOut, stopwatch, startedAt);
        }
        finally
        {
            _jobCancellations.TryRemove(id, out _);
        }
    }

    private void FailJob(
        JobRecord job,
        string backend,
        string code,
        string message,
        int? promptTokens,
        int? completionTokens,
        int? totalTokens,
        double? audioSeconds,
        long bytesIn,
        long bytesOut,
        Stopwatch stopwatch,
        DateTimeOffset startedAt)
    {
        var now = NowIso();
        job = job with
        {
            Status = ModelHostJobStatuses.Failed,
            ErrorCode = code,
            ErrorMessage = message,
            UpdatedAt = now,
            ExpiresAt = AddHoursIso(now, JobRetentionHours),
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            TotalTokens = totalTokens,
            DurationMs = stopwatch.ElapsedMilliseconds,
        };
        _service.Store.UpdateJob(job);
        RecordJobAudit(job, backend, "error", code, promptTokens, completionTokens, totalTokens, audioSeconds, bytesIn, bytesOut, stopwatch.ElapsedMilliseconds, startedAt);
    }

    private void RecordJobAudit(
        JobRecord job,
        string backend,
        string status,
        string? errorCode,
        int? promptTokens,
        int? completionTokens,
        int? totalTokens,
        double? audioSeconds,
        long bytesIn,
        long bytesOut,
        long durationMs,
        DateTimeOffset startedAt)
    {
        try
        {
            _service.RecordAudit(new AuditRecord(
                job.Id, job.AppId, job.AliasId, backend, job.UpstreamModel, job.IsCloud, job.Consent,
                status, errorCode, promptTokens, completionTokens, totalTokens, audioSeconds, null,
                bytesIn, bytesOut, durationMs, startedAt.ToString("O")));
        }
        catch (Exception ex)
        {
            _log?.Invoke($"写 job 审计失败：id={job.Id} error={ex.GetType().Name}");
        }
    }

    private async Task<JsonObject> RunAudioJobAsync(
        JobRecord job,
        CancellationToken ct,
        Action<double, int?, int?, int?> onProgress)
    {
        var input = await File.ReadAllBytesAsync(job.InputPath!, ct).ConfigureAwait(false);
        var (info, pcm) = WavFormat.ExtractPcm16kMono(input);
        var windows = ModelHostWavChunker.Split(pcm);
        var alias = _service.ResolveAlias(job.AppId, job.AliasId, ModelHostConstants.CapabilityAsr);

        string? language = null;
        string? prompt = null;
        var metaPath = Path.Combine(_jobsDirectory, job.Id + ".meta.json");
        if (File.Exists(metaPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(metaPath, ct).ConfigureAwait(false));
                language = doc.RootElement.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                prompt = doc.RootElement.TryGetProperty("prompt", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            }
            catch (JsonException)
            {
            }
        }

        var segments = new JsonArray();
        var text = new StringBuilder();
        var pt = 0;
        var it = 0;
        var tt = 0;
        for (var i = 0; i < windows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var window = windows[i];
            var result = await TranscribePcmAsync(alias, job.AppId, window.Pcm, prompt, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                text.Append(result.Text);
                language ??= result.Language;
                segments.Add(new JsonObject
                {
                    ["id"] = i,
                    ["start"] = Math.Round(window.StartMs / 1000.0, 3),
                    ["end"] = Math.Round(window.EndMs / 1000.0, 3),
                    ["text"] = result.Text,
                });
            }

            pt += result.PromptTokens ?? 0;
            it += result.CompletionTokens ?? 0;
            tt += result.TotalTokens ?? 0;
            onProgress(0.05 + 0.9 * (i + 1) / windows.Count, pt, it, tt);
        }

        return new JsonObject
        {
            ["text"] = text.ToString(),
            ["language"] = language ?? "unknown",
            ["duration"] = Math.Round(info.DurationSeconds, 3),
            ["segments"] = segments,
        };
    }

    private async Task<(JsonObject Result, long BytesIn, long BytesOut, int? PromptTokens, int? CompletionTokens, int? TotalTokens)> RunChatJobAsync(
        JobRecord job,
        CancellationToken ct)
    {
        var input = await File.ReadAllBytesAsync(job.InputPath!, ct).ConfigureAwait(false);
        var alias = _service.ResolveAlias(job.AppId, job.AliasId, ModelHostConstants.CapabilityChat);
        await using var response = await InvokeBackendAsync(
            alias,
            job.AppId,
            "chat/completions",
            input,
            stream: false,
            ModelHostConstants.CapabilityChat,
            ct).ConfigureAwait(false);
        var bytes = response.Buffer ?? [];
        var usage = new CallContext();
        ParseUsage(bytes, usage);
        var node = JsonNode.Parse(bytes) as JsonObject ?? throw ModelHostException.BackendError("异步 chat 响应不是 JSON 对象。");
        return (node, input.Length, bytes.Length, usage.PromptTokens, usage.CompletionTokens, usage.TotalTokens);
    }

    private void PurgeExpiredJobs()
    {
        try
        {
            var now = NowIso();
            foreach (var job in _service.Store.ListExpiredJobs(now))
            {
                if (!string.IsNullOrWhiteSpace(job.InputPath)) TryDeleteFile(job.InputPath!);
                if (!string.IsNullOrWhiteSpace(job.ResultPath)) TryDeleteFile(job.ResultPath!);
                TryDeleteFile(Path.Combine(_jobsDirectory, job.Id + ".meta.json"));
                _service.Store.DeleteJob(job.Id);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"清理过期 job 失败：{ex.GetType().Name}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string NowIso() => DateTimeOffset.UtcNow.ToString("O");

    private static string AddHoursIso(string iso, int hours) =>
        DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture)
            .ToUniversalTime()
            .AddHours(hours)
            .ToString("O");
}
