using System.Text;
using SDemo.ModelHost.CloudProviders;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;
using SDemo.ModelHost.LocalRuntimes;
using SDemo.ModelHost.Storage;

namespace SDemo.ModelHost.Host;

public sealed class ModelHostInstance : IDisposable
{
    private readonly LlamaBackendInvoker _llama;
    private readonly OpenAiCompatibleBackendInvoker _cloud;
    private int _disposed;

    internal ModelHostInstance(
        ModelHostServer server,
        ModelHostStore store,
        ModelHostService service,
        ModelHostTokenProvisioner tokens,
        LlamaBackendInvoker llama,
        OpenAiCompatibleBackendInvoker cloud,
        string dataDirectory,
        string localDataDirectory,
        string tokenDirectory,
        string adminToken,
        string runtimeTokenFile)
    {
        Server = server;
        Store = store;
        Service = service;
        Tokens = tokens;
        _llama = llama;
        _cloud = cloud;
        DataDirectory = dataDirectory;
        LocalDataDirectory = localDataDirectory;
        TokenDirectory = tokenDirectory;
        AdminToken = adminToken;
        RuntimeTokenFile = runtimeTokenFile;
    }

    public ModelHostServer Server { get; }

    public ModelHostStore Store { get; }

    public ModelHostService Service { get; }

    public ModelHostTokenProvisioner Tokens { get; }

    public string DataDirectory { get; }

    public string LocalDataDirectory { get; }

    public string TokenDirectory { get; }

    public string AdminToken { get; }

    public string RuntimeTokenFile { get; }

    public string AdminUrl => Server.BaseUrl + "/admin";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { Server.Dispose(); } catch { }
        try { ModelHostRuntimeFile.Delete(); } catch { }
        try { _llama.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        try { _cloud.Dispose(); } catch { }
    }
}

/// <summary>组合根抽取：CLI 与 WPF 管理台共用同一套启动流程（SQLite/token/模型运行时/回环服务/运行期文件）。</summary>
public static class ModelHostRuntimeLauncher
{
    public static ModelHostInstance Start(
        string? dataDirectory = null,
        string? localDataDirectory = null,
        int port = 0,
        Action<string>? log = null,
        bool writeRuntimeFile = true)
    {
        var dataDir = Path.GetFullPath(dataDirectory ?? ModelHostPaths.DefaultAppDataDirectory);
        var localDir = Path.GetFullPath(localDataDirectory ?? ModelHostPaths.DefaultLocalDataDirectory);
        var database = new ModelHostDatabase(dataDir);
        database.EnsureSchema();
        var store = new ModelHostStore(database);
        var service = new ModelHostService(store);
        var tokenProvisioner = new ModelHostTokenProvisioner(store, ModelHostPaths.TokenDirectory);

        var secrets = new DpapiSecretStore(localDir);
        var adminToken = ModelHostAdminToken.Ensure(localDir);
        foreach (var info in tokenProvisioner.EnsureAll())
        {
            log?.Invoke($"token：{info.AppId} -> {info.Path}");
        }

        var runtimeToken = ModelHostIds.NewToken();
        var runtimeTokenFile = Path.Combine(localDir, "runtime.token");
        Directory.CreateDirectory(localDir);
        File.WriteAllText(runtimeTokenFile, runtimeToken, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var llama = new LlamaBackendInvoker(localDir, new LlamaBackendOptions
        {
            Log = msg => log?.Invoke(msg),
        });
        var cloud = new OpenAiCompatibleBackendInvoker(store, secrets, msg => log?.Invoke(msg));
        var server = new ModelHostServer(service, llama, cloud, msg => log?.Invoke(msg),
            localDataDirectory: localDir, adminToken: adminToken);
        try
        {
            server.Start(port);
            if (writeRuntimeFile)
            {
                ModelHostRuntimeFile.Write(server.Port, dataDir, localDir, ModelHostPaths.TokenDirectory,
                    runtimeToken, runtimeTokenFile);
            }
        }
        catch
        {
            server.Dispose();
            cloud.Dispose();
            llama.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        return new ModelHostInstance(server, store, service, tokenProvisioner, llama, cloud,
            dataDir, localDir, ModelHostPaths.TokenDirectory, adminToken, runtimeTokenFile);
    }
}
