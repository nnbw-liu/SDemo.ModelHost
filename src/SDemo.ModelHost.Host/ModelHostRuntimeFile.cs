using System.Text.Json;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Host;

/// <summary>
/// 运行期连接信息：按 hub-app schema 写入 %LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost.json，
/// 追加 tokenDirectory / apiBase / modelHostProtocolVersion（Hub 忽略未知字段）。
/// 运行期 token 每次启动更换；per-app token 另存 tokenDirectory。
/// </summary>
public static class ModelHostRuntimeFile
{
    public static void Write(
        int port,
        string appDataDirectory,
        string localDataDirectory,
        string tokenDirectory,
        string runtimeToken,
        string tokenFile)
    {
        Directory.CreateDirectory(ModelHostPaths.RuntimeDirectory);
        var baseUrl = $"http://127.0.0.1:{port}";
        var startedAt = DateTimeOffset.UtcNow.ToString("O");
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["appId"] = ModelHostConstants.AppId,
            ["displayName"] = ModelHostConstants.DisplayName,
            ["version"] = ModelHostConstants.AppVersion,
            ["kind"] = "app",
            ["executable"] = Environment.ProcessPath ?? string.Empty,
            ["arguments"] = Array.Empty<string>(),
            ["workingDirectory"] = AppContext.BaseDirectory,
            ["port"] = port,
            ["baseUrl"] = baseUrl,
            ["token"] = runtimeToken,
            ["pid"] = Environment.ProcessId,
            ["startedAt"] = startedAt,
            ["state"] = "running",
            ["startupTimeoutMs"] = 8000,
            ["widgets"] = Array.Empty<object>(),
            ["tokenFile"] = tokenFile,
            ["tokenDirectory"] = tokenDirectory,
            ["apiBase"] = baseUrl + "/v1",
            ["modelHostProtocolVersion"] = ModelHostConstants.ProtocolVersion,
            ["healthUrl"] = baseUrl + ModelHostConstants.HealthPath,
            ["appDataDirectory"] = appDataDirectory,
            ["localDataDirectory"] = localDataDirectory,
        };

        var path = ModelHostPaths.RuntimeFile();
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(payload, ModelHostJson.Wire));
        File.Move(temp, path, overwrite: true);
    }

    public static void Delete()
    {
        try
        {
            var path = ModelHostPaths.RuntimeFile();
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 退出清理失败不阻塞。
        }
    }
}
