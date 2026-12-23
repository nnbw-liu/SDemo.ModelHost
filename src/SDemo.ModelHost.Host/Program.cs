using System.Text;
using SDemo.ModelHost.CloudProviders;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;
using SDemo.ModelHost.Host;
using SDemo.ModelHost.LocalRuntimes;
using SDemo.ModelHost.Storage;

Console.OutputEncoding = Encoding.UTF8;

var options = HostOptions.Parse(args);
if (options.ShowHelp)
{
    HostOptions.PrintHelp();
    return 0;
}

var database = new ModelHostDatabase(options.DataDirectory);
database.EnsureSchema();
var store = new ModelHostStore(database);
var service = new ModelHostService(store);
var tokenProvisioner = new ModelHostTokenProvisioner(store, options.TokenDirectory ?? ModelHostPaths.TokenDirectory);
var secrets = new DpapiSecretStore(options.LocalDataDirectory);
var modelRepo = new ModelHostModelRepository(options.LocalDataDirectory);

if (options.PrintAdminToken)
{
    Console.WriteLine(ModelHostAdminToken.Ensure(options.LocalDataDirectory));
    return 0;
}

if (options.ListModels)
{
    foreach (var entry in modelRepo.List())
    {
        var path = Path.Combine(modelRepo.ModelsDirectory, entry.FileName);
        Console.WriteLine($"{entry.Id}\t{(File.Exists(path) ? "OK" : "MISSING")}\t{entry.SizeBytes}\t{entry.Sha256}\t{entry.FileName}\t{entry.Url ?? ""}");
    }

    return 0;
}

if (options.ImportModelId is { Length: > 0 } importId)
{
    if (string.IsNullOrWhiteSpace(options.ModelPath))
    {
        Console.Error.WriteLine("--import-model 需要 --file <模型文件>。");
        return 2;
    }

    var entry = modelRepo.Import(
        importId, options.ModelPath!, options.Sha256, options.ModelUrl,
        options.MmprojPath, options.MmprojSha256);
    Console.WriteLine($"已导入模型 {entry.Id} -> {modelRepo.ModelsDirectory}\\{entry.FileName}（sha256={entry.Sha256}）");
    return 0;
}

if (options.DownloadModelId is { Length: > 0 } downloadId)
{
    var entry = await modelRepo.DownloadAsync(downloadId);
    Console.WriteLine($"已下载模型 {entry.Id}（{entry.SizeBytes} bytes，sha256 校验通过）");
    return 0;
}

if (options.IssueTokenFor is { Length: > 0 } appId)
{
    var info = tokenProvisioner.Issue(appId);
    Console.WriteLine(tokenProvisioner.ReadToken(appId));
    Console.Error.WriteLine($"token 文件：{info.Path}");
    return 0;
}

if (options.ListTokens)
{
    foreach (var info in tokenProvisioner.List())
    {
        var token = info.Exists ? tokenProvisioner.ReadToken(info.AppId) : null;
        Console.WriteLine($"{info.AppId}\t{info.Path}\t{(token ?? "(未签发)")}");
    }

    return 0;
}

if (options.AddLocalAlias is { Length: > 0 } localAliasId)
{
    if (string.IsNullOrWhiteSpace(options.ModelPath))
    {
        Console.Error.WriteLine("--add-local-alias 需要 --model <路径>。");
        return 2;
    }

    var mode = string.IsNullOrWhiteSpace(options.Mode)
        ? localAliasId.StartsWith("embed", StringComparison.Ordinal) ? ModelHostConstants.LocalModeEmbedding
        : localAliasId.StartsWith("rerank", StringComparison.Ordinal) ? ModelHostConstants.LocalModeRerank
        : localAliasId.StartsWith("asr", StringComparison.Ordinal) ? ModelHostConstants.LocalModeAsr
        : localAliasId.StartsWith("tts", StringComparison.Ordinal) || localAliasId.StartsWith("speech", StringComparison.Ordinal) ? ModelHostConstants.LocalModeTts
        : ModelHostConstants.LocalModeChat
        : options.Mode!.Trim().ToLowerInvariant();
    var defaultCapability = mode switch
    {
        ModelHostConstants.LocalModeEmbedding => ModelHostConstants.CapabilityEmbedding,
        ModelHostConstants.LocalModeRerank => ModelHostConstants.CapabilityRerank,
        ModelHostConstants.LocalModeAsr => ModelHostConstants.CapabilityAsr,
        ModelHostConstants.LocalModeTts => ModelHostConstants.CapabilitySpeech,
        _ => ModelHostConstants.CapabilityChat,
    };
    var capabilities = ParseList(options.Capabilities, [defaultCapability]);
    var apps = ParseList(options.Apps, ModelHostConstants.ProvisionedApps);
    var runtimeDirectory = string.IsNullOrWhiteSpace(options.RuntimeDirectory)
        ? ModelHostPaths.DefaultLlamaRuntimeDirectory(options.LocalDataDirectory)
        : options.RuntimeDirectory;
    store.UpsertLocalAlias(new LocalAliasInput(
        localAliasId,
        options.ModelPath!,
        runtimeDirectory!,
        options.Device,
        options.OpenVinoDevice,
        options.ContextSize,
        options.GpuLayers,
        capabilities,
        apps,
        options.Description,
        options.TimeoutSeconds,
        mode,
        options.MmprojPath,
        options.Pooling,
        options.TtsLang,
        options.TtsVoice));
    Console.WriteLine($"已保存本地别名 {localAliasId}（mode={mode}, model={options.ModelPath}, device={options.Device ?? "auto"}, apps={string.Join(',', apps)}）。");
    return 0;
}

if (options.AddCloudAlias is { Length: > 0 } cloudAliasId)
{
    if (string.IsNullOrWhiteSpace(options.BaseUrl) || string.IsNullOrWhiteSpace(options.UpstreamModel))
    {
        Console.Error.WriteLine("--add-cloud-alias 需要 --base-url <OpenAI base URL> 与 --upstream-model <模型名>。");
        return 2;
    }

    var capabilities = ParseList(options.Capabilities, [ModelHostConstants.CapabilityChat]);
    var apps = ParseList(options.Apps, ModelHostConstants.ProvisionedApps);
    var providerId = string.IsNullOrWhiteSpace(options.ProviderId) ? cloudAliasId + ".provider" : options.ProviderId!;
    var secretName = "provider:" + providerId;
    if (!string.IsNullOrWhiteSpace(options.ApiKey))
    {
        secrets.SetSecret(secretName, options.ApiKey!);
    }

    var providerKind = string.IsNullOrWhiteSpace(options.ProviderKind)
        ? ModelHostProviderKinds.OpenAiCompatible
        : options.ProviderKind.Trim().ToLowerInvariant();
    store.UpsertProvider(new ProviderInput(
        providerId,
        providerId,
        options.BaseUrl!,
        secretName,
        capabilities,
        true,
        options.TimeoutSeconds,
        providerKind));
    store.UpsertCloudAlias(new CloudAliasInput(
        cloudAliasId,
        providerId,
        options.UpstreamModel!,
        capabilities,
        apps,
        options.Description,
        options.TimeoutSeconds));
    Console.WriteLine($"已保存云端别名 {cloudAliasId}（provider={providerId}, upstream={options.UpstreamModel}, apps={string.Join(',', apps)}）。");
    return 0;
}

if (options.RemoveAlias is { Length: > 0 } removeId)
{
    var removed = store.DeleteAlias(removeId);
    Console.WriteLine(removed ? $"已删除别名 {removeId}。" : $"别名不存在：{removeId}");
    return removed ? 0 : 1;
}

if (options.ListAliases)
{
    foreach (var alias in store.ListAliases())
    {
        var acl = store.ListAliasAcl(alias.Id);
        var target = alias.Backend == ModelHostConstants.BackendLocal
            ? $"model={alias.LocalModelPath} mode={alias.LocalMode ?? "chat"} device={alias.LocalDevice ?? "auto"} openvino={alias.LocalOpenVinoDevice ?? "(env)"}"
            : $"provider={alias.ProviderId} upstream={alias.UpstreamModel}";
        Console.WriteLine(
            $"{alias.Id}\t{alias.Backend}\t[{string.Join(',', alias.Capabilities)}]\t{target}\tapps={string.Join(',', acl)}");
    }

    return 0;
}

if (options.ListAudit > 0)
{
    Console.WriteLine("createdAt\tappId\talias\tbackend\tstatus\terror\ttokensIn\ttokensOut\ttotal\taudioSec\tbytesIn\tbytesOut\tdurationMs\tcostCny");
    foreach (var a in store.ListAudit(options.ListAudit))
    {
        Console.WriteLine(string.Join('\t',
            a.CreatedAt, a.AppId, a.AliasId ?? "", a.Backend ?? "", a.Status, a.ErrorCode ?? "",
            a.PromptTokens?.ToString() ?? "", a.CompletionTokens?.ToString() ?? "",
            a.TotalTokens?.ToString() ?? "", a.AudioSeconds?.ToString("0.###") ?? "",
            a.BytesIn, a.BytesOut, a.DurationMs, a.CostCny?.ToString("0.####") ?? "null"));
    }

    return 0;
}

if (options.UsageDays >= 0)
{
    Console.WriteLine("appId\talias\tcalls\tpromptTokens\tcompletionTokens\ttotalTokens\taudioSeconds\tbytesIn\tbytesOut\tcostCny");
    foreach (var u in store.GetUsageSummary(options.UsageDays))
    {
        Console.WriteLine(string.Join('\t',
            u.AppId, u.AliasId ?? "", u.Calls, u.PromptTokens, u.CompletionTokens, u.TotalTokens,
            u.AudioSeconds.ToString("0.###"), u.BytesIn, u.BytesOut, u.CostCny?.ToString("0.####") ?? "null"));
    }

    return 0;
}

if (options.ListJobs)
{
    Console.WriteLine("id\tappId\tkind\tmodel\tstatus\tprogress\tcreatedAt\texpiresAt\terror");
    foreach (var job in store.ListJobs())
    {
        Console.WriteLine(string.Join('\t',
            job.Id, job.AppId, job.Kind, job.AliasId, job.Status,
            job.Progress?.ToString("0.###") ?? "", job.CreatedAt, job.ExpiresAt ?? "", job.ErrorCode ?? ""));
    }

    return 0;
}

if (options.VerifyModels)
{
    var failed = 0;
    foreach (var entry in modelRepo.List())
    {
        var (ok, detail) = modelRepo.Verify(entry.Id);
        Console.WriteLine($"{(ok ? "OK" : "FAIL")}\tmanifest\t{entry.Id}\t{detail}");
        if (!ok) failed++;
    }

    foreach (var alias in store.ListAliases().Where(a => a.Backend == ModelHostConstants.BackendLocal))
    {
        foreach (var (label, path) in new[] { ("model", alias.LocalModelPath), ("mmproj", alias.LocalMmprojPath) })
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (!File.Exists(path))
            {
                Console.WriteLine($"MISSING\t{alias.Id}\t{label}\t{path}");
                failed++;
                continue;
            }

            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            Console.WriteLine($"OK\t{alias.Id}\t{label}\t{new FileInfo(path).Length}\t{hash}\t{path}");
        }
    }

    return failed == 0 ? 0 : 1;
}

// 首次启动给白名单应用各签一个 token；已有且仍有效的不动。
var provisioned = tokenProvisioner.EnsureAll();
foreach (var info in provisioned)
{
    Log($"token：{info.AppId} -> {info.Path}");
}

var runtimeToken = ModelHostIds.NewToken();
var runtimeTokenFile = Path.Combine(options.LocalDataDirectory, "runtime.token");
Directory.CreateDirectory(options.LocalDataDirectory);
File.WriteAllText(runtimeTokenFile, runtimeToken, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
var adminToken = ModelHostAdminToken.Ensure(options.LocalDataDirectory);

var logAction = new Action<string>(Log);
await using var llamaBackend = new LlamaBackendInvoker(options.LocalDataDirectory, new LlamaBackendOptions { Log = Log });
using var cloudBackend = new OpenAiCompatibleBackendInvoker(store, secrets, Log);

using var server = new ModelHostServer(service, llamaBackend, cloudBackend, logAction,
    localDataDirectory: options.LocalDataDirectory, adminToken: adminToken);
server.Start(options.Port);
ModelHostRuntimeFile.Write(
    server.Port,
    options.DataDirectory,
    options.LocalDataDirectory,
    options.TokenDirectory ?? ModelHostPaths.TokenDirectory,
    runtimeToken,
    runtimeTokenFile);

var adminUrl = server.BaseUrl + "/admin";
Log($"管理台：{adminUrl}（管理员 token：--admin-token，文件 {ModelHostPaths.AdminTokenFile(options.LocalDataDirectory)}）");
if (options.OpenAdmin)
{
    try
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(adminUrl) { UseShellExecute = true });
    }
    catch (Exception ex)
    {
        Log($"打开管理台失败：{ex.Message}");
    }
}

using var stopped = new ManualResetEventSlim(false);
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stopped.Set();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => stopped.Set();

Log($"sdemo.modelhost 已就绪：{server.BaseUrl}（Ctrl+C 退出）。");
stopped.Wait();

server.Stop();
ModelHostRuntimeFile.Delete();
return 0;

static string[] ParseList(string? csv, string[] defaults)
{
    if (string.IsNullOrWhiteSpace(csv))
    {
        return defaults;
    }

    return csv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
}

static void Log(string message)
{
    var line = $"[{DateTimeOffset.Now:HH:mm:ss}] {message}";
    Console.WriteLine(line);
    try
    {
        Directory.CreateDirectory(ModelHostPaths.LogDirectory);
        File.AppendAllText(ModelHostPaths.LogFile, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
}

internal sealed class HostOptions
{
    public string DataDirectory { get; private set; } = ModelHostPaths.DefaultAppDataDirectory;

    public string LocalDataDirectory { get; private set; } = ModelHostPaths.DefaultLocalDataDirectory;

    public string? TokenDirectory { get; private set; }

    public int Port { get; private set; }

    public bool ShowHelp { get; private set; }

    public string? IssueTokenFor { get; private set; }

    public bool ListTokens { get; private set; }

    public bool ListAliases { get; private set; }

    public string? RemoveAlias { get; private set; }

    public string? AddLocalAlias { get; private set; }

    public string? AddCloudAlias { get; private set; }

    public string? ModelPath { get; private set; }

    public string? RuntimeDirectory { get; private set; }

    public string? Device { get; private set; }

    public string? OpenVinoDevice { get; private set; }

    public string? Mode { get; private set; }

    public string? MmprojPath { get; private set; }

    public string? Pooling { get; private set; }

    public string? TtsLang { get; private set; }

    public string? TtsVoice { get; private set; }

    public int ListAudit { get; private set; }

    public int UsageDays { get; private set; } = -1;

    public bool ListJobs { get; private set; }

    public bool VerifyModels { get; private set; }

    public bool PrintAdminToken { get; private set; }

    public bool ListModels { get; private set; }

    public string? ImportModelId { get; private set; }

    public string? DownloadModelId { get; private set; }

    public string? Sha256 { get; private set; }

    public string? MmprojSha256 { get; private set; }

    public string? ModelUrl { get; private set; }

    public bool OpenAdmin { get; private set; }

    public int ContextSize { get; private set; }

    public int GpuLayers { get; private set; } = 99;

    public string? Capabilities { get; private set; }

    public string? Apps { get; private set; }

    public string? Description { get; private set; }

    public int TimeoutSeconds { get; private set; } = 120;

    public string? ProviderId { get; private set; }

    public string? ProviderKind { get; private set; }

    public string? BaseUrl { get; private set; }

    public string? ApiKey { get; private set; }

    public string? UpstreamModel { get; private set; }

    public static HostOptions Parse(string[] args)
    {
        var options = new HostOptions();
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            string? Next() => index + 1 < args.Length ? args[++index] : null;
            switch (arg)
            {
                case "--help" or "-h":
                    options.ShowHelp = true;
                    break;
                case "--data-dir":
                    options.DataDirectory = Path.GetFullPath(Next() ?? options.DataDirectory);
                    break;
                case "--local-dir":
                    options.LocalDataDirectory = Path.GetFullPath(Next() ?? options.LocalDataDirectory);
                    break;
                case "--token-dir":
                    options.TokenDirectory = Path.GetFullPath(Next() ?? ModelHostPaths.TokenDirectory);
                    break;
                case "--port":
                    if (int.TryParse(Next(), out var port))
                    {
                        options.Port = port;
                    }

                    break;
                case "--issue-token":
                    options.IssueTokenFor = Next();
                    break;
                case "--tokens":
                    options.ListTokens = true;
                    break;
                case "--list-aliases":
                    options.ListAliases = true;
                    break;
                case "--list-audit":
                    options.ListAudit = int.TryParse(Next(), out var auditLimit) ? Math.Clamp(auditLimit, 1, 10000) : 50;
                    break;
                case "--usage":
                    options.UsageDays = int.TryParse(Next(), out var usageDays) ? Math.Clamp(usageDays, 1, 3650) : 30;
                    break;
                case "--list-jobs":
                    options.ListJobs = true;
                    break;
                case "--verify-models":
                    options.VerifyModels = true;
                    break;
                case "--admin-token":
                    options.PrintAdminToken = true;
                    break;
                case "--open-admin":
                    options.OpenAdmin = true;
                    break;
                case "--models":
                    options.ListModels = true;
                    break;
                case "--import-model":
                    options.ImportModelId = Next();
                    break;
                case "--download-model":
                    options.DownloadModelId = Next();
                    break;
                case "--sha256":
                    options.Sha256 = Next();
                    break;
                case "--mmproj-sha256":
                    options.MmprojSha256 = Next();
                    break;
                case "--url":
                    options.ModelUrl = Next();
                    break;
                case "--file":
                    options.ModelPath = Next();
                    break;
                case "--mmproj-file":
                    options.MmprojPath = Next();
                    break;
                case "--remove-alias":
                    options.RemoveAlias = Next();
                    break;
                case "--add-local-alias":
                    options.AddLocalAlias = Next();
                    break;
                case "--add-cloud-alias":
                    options.AddCloudAlias = Next();
                    break;
                case "--model":
                    options.ModelPath = Next();
                    break;
                case "--runtime-dir":
                    options.RuntimeDirectory = Next();
                    break;
                case "--device":
                    options.Device = Next();
                    break;
                case "--openvino-device":
                    options.OpenVinoDevice = Next();
                    break;
                case "--mode":
                    options.Mode = Next();
                    break;
                case "--mmproj":
                    options.MmprojPath = Next();
                    break;
                case "--pooling":
                    options.Pooling = Next();
                    break;
                case "--tts-lang":
                    options.TtsLang = Next();
                    break;
                case "--tts-voice":
                    options.TtsVoice = Next();
                    break;
                case "--ctx":
                    if (int.TryParse(Next(), out var ctx))
                    {
                        options.ContextSize = ctx;
                    }

                    break;
                case "--ngl":
                    if (int.TryParse(Next(), out var ngl))
                    {
                        options.GpuLayers = ngl;
                    }

                    break;
                case "--capabilities":
                    options.Capabilities = Next();
                    break;
                case "--apps":
                    options.Apps = Next();
                    break;
                case "--description":
                    options.Description = Next();
                    break;
                case "--timeout":
                    if (int.TryParse(Next(), out var timeout))
                    {
                        options.TimeoutSeconds = timeout;
                    }

                    break;
                case "--provider-id":
                    options.ProviderId = Next();
                    break;
                case "--provider-kind":
                    options.ProviderKind = Next();
                    break;
                case "--base-url":
                    options.BaseUrl = Next();
                    break;
                case "--api-key":
                    options.ApiKey = Next();
                    break;
                case "--upstream-model":
                    options.UpstreamModel = Next();
                    break;
                default:
                    Console.Error.WriteLine($"未知或缺少参数的选项：{arg}");
                    options.ShowHelp = true;
                    break;
            }
        }

        return options;
    }

    public static void PrintHelp()
    {
        Console.WriteLine("""
            sdemo.modelhost —— 统一模型能力网关（回环 HTTP + per-app token + OpenAI 兼容）。

            服务：
              SDemo.ModelHost [--data-dir <目录>] [--local-dir <目录>] [--port <端口>]

            配置与 token：
              SDemo.ModelHost --issue-token <appId>        签发/轮换某个 app 的 token 并写文件
              SDemo.ModelHost --tokens                     列出白名单 app 的 token 文件与明文
              SDemo.ModelHost --add-local-alias <alias> --model <gguf路径>
                  [--mode chat|embedding|rerank|asr|tts] [--mmproj <音频投影GGUF>] [--pooling mean|cls|last|rank]
                  [--tts-lang <ISO语言>] [--tts-voice <音色>]
                  [--runtime-dir <llama.cpp运行时目录>] [--device Vulkan0|OPENVINO0|OPENVINO1|OPENVINO2]
                  [--openvino-device CPU|GPU|NPU] [--ctx <n>] [--ngl <n>]
                  [--capabilities chat,embedding,rerank,asr] [--apps sdemo.agent,...] [--description ...] [--timeout 120]
              SDemo.ModelHost --add-cloud-alias <alias> --base-url <https://.../v1>
                  --upstream-model <真实模型名> [--provider-id <id>] [--api-key <key>]
                  [--provider-kind openai-compatible|deepseek-asr|volc-asr]
                  [--capabilities chat] [--apps ...] [--timeout 60]
              SDemo.ModelHost --remove-alias <alias>
              SDemo.ModelHost --list-aliases
              SDemo.ModelHost --list-audit [条数]         查看最近审计（仅元数据）
              SDemo.ModelHost --usage [天数]              按 app/别名汇总用量（默认 30 天）
              SDemo.ModelHost --list-jobs                 查看异步任务
              SDemo.ModelHost --verify-models             校验本地模型/mmproj/模型仓清单并计算 sha256
              SDemo.ModelHost --admin-token               打印管理员 token（管理台 /admin 用）
              SDemo.ModelHost --open-admin                启动后自动用默认浏览器打开管理台
              SDemo.ModelHost --models                    列出模型仓清单
              SDemo.ModelHost --import-model <id> --file <文件> [--sha256 <hex>] [--url <url>]
                  [--mmproj-file <文件>] [--mmproj-sha256 <hex>]   导入模型到模型仓并写 sha256 清单
              SDemo.ModelHost --download-model <id>       按清单 url 下载并校验 sha256

            目录：
              配置/审计  %APPDATA%\SDemo\ModelHost\modelhost.db
              密钥/权重  %LOCALAPPDATA%\SDemo\ModelHost\（secrets.dat / runtimes / models）
              运行期     %LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost.json
              应用 token %LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost\tokens\<appId>.token
            """);
    }
}
