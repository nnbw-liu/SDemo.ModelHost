using System.Diagnostics;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Host;

/// <summary>本地 TTS：拉起 llama-tts.exe 生成 WAV（-m 主模型 / -mm mmproj / -p 文本 / -o 临时 wav）。</summary>
internal static class LocalTtsRunner
{
    public static async Task<byte[]> GenerateAsync(
        AliasRecord alias,
        string input,
        string? requestVoice,
        CancellationToken cancellationToken)
    {
        var runtimeDir = !string.IsNullOrWhiteSpace(alias.LocalRuntimeDirectory) && Directory.Exists(alias.LocalRuntimeDirectory)
            ? alias.LocalRuntimeDirectory!
            : ModelHostPaths.DefaultLlamaRuntimeDirectory;
        var executable = Path.Combine(runtimeDir, OperatingSystem.IsWindows() ? "llama-tts.exe" : "llama-tts");
        if (!File.Exists(executable))
        {
            throw ModelHostException.BackendUnavailable("本地 llama-tts 运行时未安装。");
        }

        if (string.IsNullOrWhiteSpace(alias.LocalModelPath) || !File.Exists(alias.LocalModelPath))
        {
            throw ModelHostException.BackendUnavailable("本地 TTS 模型文件不存在。");
        }

        if (!string.IsNullOrWhiteSpace(alias.LocalMmprojPath) && !File.Exists(alias.LocalMmprojPath))
        {
            throw ModelHostException.BackendUnavailable("本地 TTS mmproj 文件不存在。");
        }

        var outputPath = Path.Combine(Path.GetTempPath(), $"sdemo-modelhost-tts-{Guid.NewGuid():N}.wav");
        var args = new List<string>
        {
            "-m", alias.LocalModelPath!,
            "-p", input,
            "-o", outputPath,
        };
        if (!string.IsNullOrWhiteSpace(alias.LocalMmprojPath))
        {
            args.Add("-mm");
            args.Add(alias.LocalMmprojPath!);
        }

        if (!string.IsNullOrWhiteSpace(alias.LocalDevice))
        {
            args.Add("--device");
            args.Add(alias.LocalDevice!);
        }

        if (alias.LocalGpuLayers is >= 0)
        {
            args.Add("--n-gpu-layers");
            args.Add(alias.LocalGpuLayers.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var voice = !string.IsNullOrWhiteSpace(requestVoice) ? requestVoice!.Trim() : alias.LocalTtsVoice;
        if (!string.IsNullOrWhiteSpace(voice))
        {
            args.Add("--tts-voice");
            args.Add(voice!);
        }

        if (!string.IsNullOrWhiteSpace(alias.LocalTtsLang))
        {
            args.Add("--tts-lang");
            args.Add(alias.LocalTtsLang!);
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

        using var process = new Process { StartInfo = startInfo };
        var tail = new Queue<string>();
        void AddLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (tail)
            {
                tail.Enqueue(line);
                while (tail.Count > 20) tail.Dequeue();
            }
        }

        process.OutputDataReceived += (_, e) => AddLine(e.Data);
        process.ErrorDataReceived += (_, e) => AddLine(e.Data);

        try
        {
            if (!process.Start())
            {
                throw ModelHostException.BackendError("本地 TTS 引擎启动失败。");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(alias.TimeoutSeconds, 1, 3600)));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                throw ModelHostException.Timeout("本地 TTS 生成超时。", ex);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }

            if (process.ExitCode != 0)
            {
                throw ModelHostException.BackendError($"本地 TTS 生成失败（退出码 {process.ExitCode}）。");
            }

            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
            {
                throw ModelHostException.BackendError("本地 TTS 未生成音频文件。");
            }

            return await File.ReadAllBytesAsync(outputPath, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }
}
