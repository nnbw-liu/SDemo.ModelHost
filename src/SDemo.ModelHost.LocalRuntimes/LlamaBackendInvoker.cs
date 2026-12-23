using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.LocalRuntimes;

public sealed class LlamaBackendOptions
{
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromMilliseconds(ModelHostConstants.DefaultStartupTimeoutMs);

    public Action<string>? Log { get; init; }
}

/// <summary>
/// 本地 llama.cpp 运行时：每个别名一个 llama-server 子进程（回环随机端口）。
/// 支持单个二进制同时加载 OpenVINO 与 Vulkan 后端：
/// - Vulkan：--device Vulkan0；
/// - OpenVINO：--device OPENVINOn，并通过 GGML_OPENVINO_DEVICE(CPU/GPU/NPU) 选择实际设备。
/// 进程崩溃/退出后下次调用自动重启；ModelHost 退出时统一回收。
/// </summary>
public sealed class LlamaBackendInvoker : IBackendInvoker, IAsyncDisposable
{
    private readonly string _defaultRuntimeDirectory;
    private readonly LlamaBackendOptions _options;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public LlamaBackendInvoker(string localDataDirectory, LlamaBackendOptions? options = null)
    {
        _defaultRuntimeDirectory = ModelHostPaths.DefaultLlamaRuntimeDirectory;
        _options = options ?? new LlamaBackendOptions();
    }

    public async Task<BackendResponse> InvokeAsync(
        AliasRecord alias,
        string endpoint,
        byte[] requestBody,
        bool stream,
        CancellationToken cancellationToken)
    {
        var session = await EnsureStartedAsync(alias, cancellationToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(alias.TimeoutSeconds, 1, 3600)));
        var timeout = timeoutCts.Token;

        var url = $"http://127.0.0.1:{session.Port}/v1/{endpoint.TrimStart('/')}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.ApiKey);
        var content = new ByteArrayContent(requestBody);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Content = content;

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw ModelHostException.Timeout("本地推理超时。", ex);
        }
        catch (HttpRequestException ex)
        {
            await DropSessionAsync(alias.Id, session).ConfigureAwait(false);
            throw ModelHostException.BackendUnavailable("本地推理引擎不可达。", ex);
        }
        catch (IOException ex)
        {
            await DropSessionAsync(alias.Id, session).ConfigureAwait(false);
            throw ModelHostException.BackendUnavailable("本地推理引擎不可达。", ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            _options.Log?.Invoke($"llama.cpp 返回非成功状态：alias={alias.Id} status={status}");
            throw ModelHostException.BackendError($"本地推理引擎返回错误（HTTP {status}）。");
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
            throw ModelHostException.Timeout("本地推理超时。", ex);
        }
        catch (HttpRequestException ex)
        {
            response.Dispose();
            throw ModelHostException.BackendError("本地推理响应读取失败。", ex);
        }
    }

    private async Task<Session> EnsureStartedAsync(AliasRecord alias, CancellationToken cancellationToken)
    {
        if (_sessions.TryGetValue(alias.Id, out var existing) && existing.IsAlive && existing.Fingerprint == Fingerprint(alias))
        {
            return existing;
        }

        var gate = _gates.GetOrAdd(alias.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_sessions.TryGetValue(alias.Id, out existing) && existing.IsAlive && existing.Fingerprint == Fingerprint(alias))
            {
                return existing;
            }

            if (existing is not null)
            {
                await existing.StopAsync().ConfigureAwait(false);
                _sessions.TryRemove(alias.Id, out _);
            }

            var session = await StartAsync(alias, cancellationToken).ConfigureAwait(false);
            _sessions[alias.Id] = session;
            return session;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Session> StartAsync(AliasRecord alias, CancellationToken cancellationToken)
    {
        if (!string.Equals(alias.LocalRuntime, "llama.cpp", StringComparison.OrdinalIgnoreCase))
        {
            throw ModelHostException.BackendUnavailable($"未支持的本地运行时：{alias.LocalRuntime}");
        }

        var runtimeDir = !string.IsNullOrWhiteSpace(alias.LocalRuntimeDirectory) && Directory.Exists(alias.LocalRuntimeDirectory)
            ? alias.LocalRuntimeDirectory!
            : _defaultRuntimeDirectory;
        var executable = Path.Combine(runtimeDir, OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server");
        if (!File.Exists(executable))
        {
            throw ModelHostException.BackendUnavailable(
                "本地 llama.cpp 运行时未安装；请先运行 tools/setup-llama-runtime.ps1。");
        }

        if (string.IsNullOrWhiteSpace(alias.LocalModelPath) || !File.Exists(alias.LocalModelPath))
        {
            throw ModelHostException.BackendUnavailable("本地模型权重文件不存在。");
        }

        var mode = string.IsNullOrWhiteSpace(alias.LocalMode)
            ? ModelHostConstants.LocalModeChat
            : alias.LocalMode!;
        if (mode == ModelHostConstants.LocalModeTts)
        {
            throw ModelHostException.BackendUnavailable("TTS 别名由 llama-tts.exe 处理，不能用于该端点。");
        }

        if (mode == ModelHostConstants.LocalModeAsr)
        {
            if (string.IsNullOrWhiteSpace(alias.LocalMmprojPath) || !File.Exists(alias.LocalMmprojPath))
            {
                throw ModelHostException.BackendUnavailable("ASR 本地别名缺少可用的 mmproj 音频投影文件。");
            }
        }

        var port = FindFreePort();
        var apiKey = ModelHostIds.NewToken();
        var contextSize = alias.LocalContextSize is > 0
            ? alias.LocalContextSize.Value
            : mode == ModelHostConstants.LocalModeAsr ? 8192 : 0;
        var args = new List<string>
        {
            "--host", "127.0.0.1",
            "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--model", alias.LocalModelPath!,
            "--alias", alias.Id,
            "--api-key", apiKey,
            "--no-webui",
        };
        if (!string.IsNullOrWhiteSpace(alias.LocalDevice))
        {
            args.Add("--device");
            args.Add(alias.LocalDevice!);
        }

        if (contextSize > 0)
        {
            args.Add("--ctx-size");
            args.Add(contextSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (alias.LocalGpuLayers is >= 0)
        {
            args.Add("--n-gpu-layers");
            args.Add(alias.LocalGpuLayers.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(alias.LocalPooling))
        {
            args.Add("--pooling");
            args.Add(alias.LocalPooling!);
        }

        switch (mode)
        {
            case ModelHostConstants.LocalModeEmbedding:
                args.Add("--embedding");
                break;
            case ModelHostConstants.LocalModeRerank:
                args.Add("--reranking");
                break;
            case ModelHostConstants.LocalModeAsr:
                args.Add("--mmproj");
                args.Add(alias.LocalMmprojPath!);
                args.Add("--jinja");
                break;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = runtimeDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (!string.IsNullOrWhiteSpace(alias.LocalOpenVinoDevice))
        {
            startInfo.Environment["GGML_OPENVINO_DEVICE"] = alias.LocalOpenVinoDevice!;
        }

        var lines = new ConcurrentQueue<string>();
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendLine(lines, e.Data);
        process.ErrorDataReceived += (_, e) => AppendLine(lines, e.Data);

        try
        {
            if (!process.Start())
            {
                throw ModelHostException.BackendUnavailable("本地推理引擎启动失败。");
            }
        }
        catch (Exception ex) when (ex is not ModelHostException)
        {
            process.Dispose();
            throw ModelHostException.BackendUnavailable("本地推理引擎启动失败。", ex);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var session = new Session(alias.Id, port, process, lines, Fingerprint(alias), apiKey);
        _options.Log?.Invoke(
            $"启动 llama.cpp：alias={alias.Id} port={port} mode={mode} device={alias.LocalDevice ?? "(auto)"} "
            + $"openvino={alias.LocalOpenVinoDevice ?? "(env)"}");

        var deadline = DateTimeOffset.UtcNow + _options.StartupTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                var detail = Tail(lines);
                session.Dispose();
                _options.Log?.Invoke($"llama.cpp 提前退出：alias={alias.Id} exit={process.ExitCode}\n{detail}");
                throw ModelHostException.BackendUnavailable("本地推理引擎启动失败。");
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/health");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return session;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        session.Dispose();
        _options.Log?.Invoke($"llama.cpp 启动超时：alias={alias.Id}\n{Tail(lines)}");
        throw ModelHostException.Timeout("本地推理引擎启动超时。");
    }

    private async Task DropSessionAsync(string aliasId, Session session)
    {
        if (_sessions.TryGetValue(aliasId, out var current) && ReferenceEquals(current, session))
        {
            _sessions.TryRemove(aliasId, out _);
            await session.StopAsync().ConfigureAwait(false);
        }
    }

    private static string Fingerprint(AliasRecord alias) => string.Join(
        '|',
        alias.LocalRuntimeDirectory,
        alias.LocalModelPath,
        alias.LocalDevice,
        alias.LocalOpenVinoDevice,
        alias.LocalContextSize,
        alias.LocalGpuLayers,
        alias.LocalMode,
        alias.LocalMmprojPath,
        alias.LocalPooling,
        string.Join(',', alias.Capabilities));

    private static void AppendLine(ConcurrentQueue<string> lines, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lines.Enqueue(line);
        while (lines.Count > 80 && lines.TryDequeue(out _))
        {
        }
    }

    private static string Tail(ConcurrentQueue<string> lines) =>
        string.Join(Environment.NewLine, lines.TakeLast(12));

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var pair in _sessions.ToArray())
        {
            if (_sessions.TryRemove(pair.Key, out var session))
            {
                await session.StopAsync().ConfigureAwait(false);
            }
        }

        _http.Dispose();
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }
    }

    private sealed class Session
    {
        private readonly Process _process;
        private readonly ConcurrentQueue<string> _lines;
        private int _stopped;

        public Session(string aliasId, int port, Process process, ConcurrentQueue<string> lines, string fingerprint, string apiKey)
        {
            AliasId = aliasId;
            Port = port;
            _process = process;
            _lines = lines;
            Fingerprint = fingerprint;
            ApiKey = apiKey;
        }

        public string AliasId { get; }

        public int Port { get; }

        public string Fingerprint { get; }

        public string ApiKey { get; }

        public bool IsAlive
        {
            get
            {
                try
                {
                    return _process.HasExited == false;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }

        public string TailLines() => Tail(_lines);

        public async Task StopAsync()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 1)
            {
                return;
            }

            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 退出清理失败不阻塞。
            }
            finally
            {
                _process.Dispose();
            }
        }

        public void Dispose()
        {
            _ = StopAsync();
        }
    }
}
