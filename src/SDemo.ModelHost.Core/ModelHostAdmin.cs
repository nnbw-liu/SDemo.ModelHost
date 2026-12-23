using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Core;

public static class ModelHostAdminToken
{
    public static string Ensure(string localDataDirectory)
    {
        Directory.CreateDirectory(localDataDirectory);
        var path = ModelHostPaths.AdminTokenFile(localDataDirectory);
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length >= 32)
            {
                return existing;
            }
        }

        var token = ModelHostIds.NewToken();
        var temp = path + ".tmp";
        File.WriteAllText(temp, token, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
        Restrict(path);
        return token;
    }

    private static void Restrict(string path)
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
                        user, FileSystemRights.FullControl, AccessControlType.Allow));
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
        }
    }
}

public sealed record ModelManifestEntry(
    string Id,
    string FileName,
    string Sha256,
    long SizeBytes,
    string? Url = null,
    string? MmprojFileName = null,
    string? MmprojSha256 = null,
    long? MmprojSizeBytes = null,
    string? AddedAt = null);

public sealed record ModelManifestDocument(int SchemaVersion, List<ModelManifestEntry> Models);

/// <summary>本地模型仓：%LOCALAPPDATA%\SDemo\ModelHost\models\ 下的文件与 models.json（sha256 清单）。</summary>
public sealed class ModelHostModelRepository
{
    private readonly string _localDataDirectory;
    private readonly string _modelsDirectory;
    private readonly string _manifestPath;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public ModelHostModelRepository(string localDataDirectory)
    {
        _localDataDirectory = localDataDirectory;
        _modelsDirectory = ModelHostPaths.ModelsDirectory(localDataDirectory);
        _manifestPath = Path.Combine(_modelsDirectory, "models.json");
        Directory.CreateDirectory(_modelsDirectory);
    }

    public string ModelsDirectory => _modelsDirectory;

    public IReadOnlyList<ModelManifestEntry> List() => Load().Models;

    public ModelManifestEntry Import(
        string id,
        string sourcePath,
        string? expectedSha256 = null,
        string? url = null,
        string? mmprojSourcePath = null,
        string? mmprojExpectedSha256 = null)
    {
        ValidateId(id);
        if (!File.Exists(sourcePath))
            throw ModelHostException.BadRequest($"模型文件不存在：{sourcePath}");
        var sha = ComputeSha256(sourcePath);
        if (!string.IsNullOrWhiteSpace(expectedSha256)
            && !string.Equals(sha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw ModelHostException.BadRequest("模型 sha256 校验失败。");
        }

        var fileName = Path.GetFileName(sourcePath);
        var dest = Path.Combine(_modelsDirectory, fileName);
        CopyIfNeeded(sourcePath, dest);
        var size = new FileInfo(dest).Length;

        string? mmprojName = null, mmprojSha = null;
        long? mmprojSize = null;
        if (!string.IsNullOrWhiteSpace(mmprojSourcePath))
        {
            if (!File.Exists(mmprojSourcePath))
                throw ModelHostException.BadRequest($"mmproj 文件不存在：{mmprojSourcePath}");
            mmprojSha = ComputeSha256(mmprojSourcePath);
            if (!string.IsNullOrWhiteSpace(mmprojExpectedSha256)
                && !string.Equals(mmprojSha, mmprojExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw ModelHostException.BadRequest("mmproj sha256 校验失败。");
            }

            mmprojName = Path.GetFileName(mmprojSourcePath);
            var mmDest = Path.Combine(_modelsDirectory, mmprojName);
            CopyIfNeeded(mmprojSourcePath, mmDest);
            mmprojSize = new FileInfo(mmDest).Length;
        }

        var entry = new ModelManifestEntry(
            id, fileName, sha, size,
            string.IsNullOrWhiteSpace(url) ? null : url.Trim(),
            mmprojName, mmprojSha, mmprojSize,
            DateTimeOffset.UtcNow.ToString("O"));
        var document = Load();
        document.Models.RemoveAll(m => string.Equals(m.Id, id, StringComparison.Ordinal));
        document.Models.Add(entry);
        document.Models.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        Save(document);
        return entry;
    }

    public (bool Ok, string Detail) Verify(string id)
    {
        var entry = Load().Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal));
        if (entry is null)
            return (false, $"清单中不存在：{id}");
        var path = Path.Combine(_modelsDirectory, entry.FileName);
        if (!File.Exists(path))
            return (false, $"文件缺失：{path}");
        if (!string.Equals(ComputeSha256(path), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            return (false, $"sha256 不匹配：{entry.FileName}");
        if (entry.MmprojFileName is not null)
        {
            var mmPath = Path.Combine(_modelsDirectory, entry.MmprojFileName);
            if (!File.Exists(mmPath))
                return (false, $"mmproj 缺失：{mmPath}");
            if (!string.Equals(ComputeSha256(mmPath), entry.MmprojSha256, StringComparison.OrdinalIgnoreCase))
                return (false, $"mmproj sha256 不匹配：{entry.MmprojFileName}");
        }

        return (true, $"{entry.FileName} ({entry.SizeBytes} bytes)");
    }

    public async Task<ModelManifestEntry> DownloadAsync(string id, CancellationToken ct = default)
    {
        var document = Load();
        var entry = document.Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal))
            ?? throw ModelHostException.BadRequest($"清单中不存在：{id}");
        if (string.IsNullOrWhiteSpace(entry.Url))
            throw ModelHostException.BadRequest($"清单中该模型未配置下载地址：{id}");

        var dest = Path.Combine(_modelsDirectory, entry.FileName);
        Directory.CreateDirectory(_modelsDirectory);
        var temp = dest + ".download";
        using (var http = new HttpClient { Timeout = TimeSpan.FromHours(2) })
        using (var response = await http.GetAsync(entry.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
                throw ModelHostException.BackendError($"模型下载失败：HTTP {(int)response.StatusCode}");
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = File.Create(temp);
            await source.CopyToAsync(target, ct).ConfigureAwait(false);
        }

        if (!string.Equals(ComputeSha256(temp), entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(temp); } catch { }
            throw ModelHostException.BadRequest("下载模型 sha256 校验失败。");
        }

        File.Move(temp, dest, overwrite: true);
        var updated = entry with { SizeBytes = new FileInfo(dest).Length };
        var index = document.Models.FindIndex(m => string.Equals(m.Id, id, StringComparison.Ordinal));
        document.Models[index] = updated;
        Save(document);
        return updated;
    }

    private ModelManifestDocument Load()
    {
        if (!File.Exists(_manifestPath))
            return new ModelManifestDocument(1, []);
        try
        {
            var text = File.ReadAllText(_manifestPath);
            var doc = JsonSerializer.Deserialize<ModelManifestDocument>(text, JsonOptions);
            return doc is null ? new ModelManifestDocument(1, []) : new ModelManifestDocument(1, doc.Models ?? []);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new ModelManifestDocument(1, []);
        }
    }

    private void Save(ModelManifestDocument document)
    {
        Directory.CreateDirectory(_modelsDirectory);
        var temp = _manifestPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(document, JsonOptions));
        File.Move(temp, _manifestPath, overwrite: true);
    }

    private static void CopyIfNeeded(string source, string dest)
    {
        var fullSource = Path.GetFullPath(source);
        var fullDest = Path.GetFullPath(dest);
        if (string.Equals(fullSource, fullDest, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        File.Copy(fullSource, fullDest, overwrite: true);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 96 || id.Any(c => c is '/' or '\\' || char.IsWhiteSpace(c) || c == '.' && id.Contains("..", StringComparison.Ordinal)))
            throw ModelHostException.BadRequest("模型 id 不合法。");
    }
}
