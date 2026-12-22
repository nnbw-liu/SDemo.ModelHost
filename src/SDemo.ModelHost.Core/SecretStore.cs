using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Core;

/// <summary>云端 Provider 密钥存储抽象。测试用内存实现，桌面用 DPAPI 实现。</summary>
public interface ISecretStore
{
    string? GetSecret(string name);

    void SetSecret(string name, string value);

    bool RemoveSecret(string name);
}

/// <summary>
/// DPAPI（CurrentUser）加密的 secrets.dat。整个字典加密后落盘，
/// 不进漫游目录、不进仓、不进日志；文件名由 ModelHostPaths.SecretsFile 固定。
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SDemo.ModelHost.Secrets.v1");
    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, string>? _cache;

    public DpapiSecretStore(string localDataDirectory)
    {
        Directory.CreateDirectory(localDataDirectory);
        _path = ModelHostPaths.SecretsFile(localDataDirectory);
    }

    public string? GetSecret(string name)
    {
        lock (_gate)
        {
            Load();
            return _cache!.TryGetValue(name, out var value) ? value : null;
        }
    }

    public void SetSecret(string name, string value)
    {
        lock (_gate)
        {
            Load();
            _cache![name] = value;
            Save();
        }
    }

    public bool RemoveSecret(string name)
    {
        lock (_gate)
        {
            Load();
            var removed = _cache!.Remove(name);
            if (removed)
            {
                Save();
            }

            return removed;
        }
    }

    private void Load()
    {
        if (_cache is not null)
        {
            return;
        }

        _cache = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(_path))
        {
            return;
        }

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("DPAPI 仅支持 Windows。");
            }

            var cipher = Convert.FromBase64String(File.ReadAllText(_path));
            var plain = UnprotectCore(cipher);
            var json = Encoding.UTF8.GetString(plain);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (loaded is not null)
            {
                _cache = new Dictionary<string, string>(loaded, StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or IOException or PlatformNotSupportedException)
        {
            // 换用户 / 机器或密文损坏：当作没有密钥，等待管理面重新填写。
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectCore(byte[] plain) =>
        ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectCore(byte[] cipher) =>
        ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);

    private void Save()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI 仅支持 Windows。");
        }

        var json = JsonSerializer.Serialize(_cache);
        var plain = Encoding.UTF8.GetBytes(json);
        var cipher = ProtectCore(plain);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, Convert.ToBase64String(cipher), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, _path, overwrite: true);
        RestrictToCurrentUser(_path);
    }

    private static void RestrictToCurrentUser(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new FileInfo(path);
                var security = info.GetAccessControl();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                var user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
                if (user is not null)
                {
                    security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        user,
                        System.Security.AccessControl.FileSystemRights.FullControl,
                        System.Security.AccessControl.AccessControlType.Allow));
                }

                info.SetAccessControl(security);
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception)
        {
            // 非 NTFS 环境保留默认用户目录 ACL。
        }
    }
}
