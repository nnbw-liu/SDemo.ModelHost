using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Storage;

namespace SDemo.ModelHost.Core;

/// <summary>
/// per-app token 的签发与落盘：%LOCALAPPDATA%\SDemo\Hub\apps\sdemo.modelhost\tokens\&lt;appId&gt;.token。
/// 文件存在且仍能通过 DB 校验时不动；缺失或已失效才重新签发。
/// </summary>
public sealed class ModelHostTokenProvisioner
{
    private readonly ModelHostStore _store;
    private readonly string _directory;

    public ModelHostTokenProvisioner(ModelHostStore store, string? directory = null)
    {
        _store = store;
        _directory = directory ?? ModelHostPaths.TokenDirectory;
    }

    public string Directory => _directory;

    public IReadOnlyList<TokenFileInfo> EnsureAll(IEnumerable<string>? apps = null)
    {
        var results = new List<TokenFileInfo>();
        foreach (var appId in (apps ?? ModelHostConstants.ProvisionedApps).Distinct(StringComparer.Ordinal))
        {
            results.Add(Ensure(appId));
        }

        return results;
    }

    public TokenFileInfo Ensure(string appId)
    {
        var path = PathFor(appId);
        var existing = ReadToken(appId);
        if (existing is not null
            && string.Equals(_store.Authenticate(existing), appId, StringComparison.Ordinal))
        {
            return new TokenFileInfo(appId, path, true, File.GetLastWriteTimeUtc(path), existing[..8] + "…");
        }

        return Issue(appId);
    }

    public TokenFileInfo Issue(string appId)
    {
        var path = PathFor(appId);
        var token = _store.IssueToken(appId);
        System.IO.Directory.CreateDirectory(_directory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, token, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
        RestrictToCurrentUser(path);
        return new TokenFileInfo(appId, path, true, File.GetLastWriteTimeUtc(path), token[..8] + "…");
    }

    public string? ReadToken(string appId)
    {
        var path = PathFor(appId);
        if (!File.Exists(path))
        {
            return null;
        }

        var value = File.ReadAllText(path).Trim();
        return value.Length == 0 ? null : value;
    }

    public IReadOnlyList<TokenFileInfo> List()
    {
        var results = new List<TokenFileInfo>();
        foreach (var appId in ModelHostConstants.ProvisionedApps)
        {
            var path = PathFor(appId);
            var token = ReadToken(appId);
            results.Add(new TokenFileInfo(
                appId,
                path,
                token is not null,
                token is null ? null : File.GetLastWriteTimeUtc(path),
                token is null ? null : token[..Math.Min(8, token.Length)] + "…"));
        }

        return results;
    }

    private string PathFor(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)
            || appId.Contains('/')
            || appId.Contains('\\')
            || appId.Contains("..", StringComparison.Ordinal))
        {
            throw ModelHostException.BadRequest("appId 不合法。");
        }

        return Path.Combine(_directory, appId + ".token");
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
                var user = WindowsIdentity.GetCurrent().User;
                if (user is not null)
                {
                    security.AddAccessRule(new FileSystemAccessRule(
                        user,
                        FileSystemRights.FullControl,
                        AccessControlType.Allow));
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
            // 受限环境保留默认用户目录 ACL。
        }
    }
}

public sealed record TokenFileInfo(
    string AppId,
    string Path,
    bool Exists,
    DateTime? LastWriteTimeUtc,
    string? Hint);
