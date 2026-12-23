namespace SDemo.ModelHost.Contracts;

/// <summary>本机目录约定（model-host-design.md §6）。</summary>
public static class ModelHostPaths
{
    /// <summary>配置 / 别名 / 用量 / 审计（漫游目录）。</summary>
    public static string DefaultAppDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SDemo",
        "ModelHost");

    /// <summary>密钥 / 权重 / 异步任务 / 运行时（不漫游）。</summary>
    public static string DefaultLocalDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SDemo",
        "ModelHost");

    public static string DatabaseFile(string appDataDirectory) => Path.Combine(appDataDirectory, "modelhost.db");

    public static string SecretsFile(string localDataDirectory) => Path.Combine(localDataDirectory, "secrets.dat");

    public static string AdminTokenFile(string localDataDirectory) => Path.Combine(localDataDirectory, "admin.token");

    public static string ModelsDirectory(string localDataDirectory) => Path.Combine(localDataDirectory, "models");

    public static string JobsDirectory(string localDataDirectory) => Path.Combine(localDataDirectory, "jobs");

    public static string RuntimesDirectory(string localDataDirectory) => Path.Combine(localDataDirectory, "runtimes");

    /// <summary>默认的混合后端 llama.cpp 运行时目录（OpenVINO + Vulkan）。</summary>
    public static string DefaultLlamaRuntimeDirectory(string localDataDirectory) => Path.Combine(
        RuntimesDirectory(localDataDirectory),
        "llama.cpp",
        "win-x64-openvino-vulkan");

    /// <summary>运行期连接信息，供 Hub / 应用发现本服务。</summary>
    public static string RuntimeDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SDemo",
        "Hub",
        "apps");

    public static string RuntimeFile(string appId = ModelHostConstants.AppId) =>
        Path.Combine(RuntimeDirectory, appId + ".json");

    /// <summary>per-app token 目录，文件名为 &lt;appId&gt;.token。</summary>
    public static string TokenDirectory => Path.Combine(RuntimeDirectory, ModelHostConstants.AppId, "tokens");

    public static string TokenFile(string appId) => Path.Combine(TokenDirectory, appId + ".token");

    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SDemo",
        "logs");

    public static string LogFile => Path.Combine(LogDirectory, "modelhost.log");
}
