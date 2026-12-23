using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;

namespace SDemo.ModelHost.Host;

public sealed partial class ModelHostServer
{
    private readonly string? _adminToken;

    private bool IsAdmin(HttpListenerRequest request)
    {
        if (string.IsNullOrWhiteSpace(_adminToken)) return false;
        var supplied = request.Headers["X-SDemo-Admin-Token"]?.Trim();
        if (string.IsNullOrEmpty(supplied)) return false;
        var a = Encoding.UTF8.GetBytes(supplied);
        var b = Encoding.UTF8.GetBytes(_adminToken);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private async Task HandleAdminAsync(HttpListenerRequest request, HttpListenerResponse response, string path)
    {
        if (!IsLoopbackHost(request))
        {
            throw new ModelHostException(ModelHostErrorCodes.BadRequest, "只接受本机回环 Host。");
        }

        if (path == "/admin" && IsGet(request))
        {
            var bytes = Encoding.UTF8.GetBytes(ModelHostAdminPage.Html);
            response.StatusCode = 200;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            response.Headers["Cache-Control"] = "no-store";
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            response.Close();
            return;
        }

        if (!IsAdmin(request))
        {
            throw new ModelHostException(ModelHostErrorCodes.AuthFailed, "需要管理员 token。", 401);
        }

        switch (path)
        {
            case "/v1/admin/overview":
            {
                var usage = _service.Store.GetUsageSummary(30);
                var jobs = _service.Store.ListJobs().Take(100).ToList();
                var aliases = new JsonArray();
                foreach (var alias in _service.Store.ListAliases())
                {
                    aliases.Add(new JsonObject
                    {
                        ["id"] = alias.Id,
                        ["backend"] = alias.Backend,
                        ["enabled"] = alias.Enabled,
                        ["capabilities"] = new JsonArray(alias.Capabilities.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                        ["description"] = alias.Description,
                        ["localModelPath"] = alias.LocalModelPath,
                        ["localMode"] = alias.LocalMode,
                        ["localDevice"] = alias.LocalDevice,
                        ["localOpenVinoDevice"] = alias.LocalOpenVinoDevice,
                        ["providerId"] = alias.ProviderId,
                        ["upstreamModel"] = alias.UpstreamModel,
                        ["allowedApps"] = new JsonArray(_service.Store.ListAliasAcl(alias.Id).Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
                    });
                }

                var providers = new JsonArray();
                foreach (var provider in _service.Store.ListProviders())
                {
                    providers.Add(new JsonObject
                    {
                        ["id"] = provider.Id,
                        ["kind"] = provider.Kind,
                        ["baseUrl"] = provider.BaseUrl,
                        ["enabled"] = provider.Enabled,
                        ["timeoutSeconds"] = provider.TimeoutSeconds,
                        ["hasApiKey"] = !string.IsNullOrWhiteSpace(provider.ApiKeySecretName),
                    });
                }

                await WriteAdminJsonAsync(response, new JsonObject
                {
                    ["appId"] = ModelHostConstants.AppId,
                    ["version"] = ModelHostConstants.AppVersion,
                    ["protocolVersion"] = ModelHostConstants.ProtocolVersion,
                    ["uptimeSeconds"] = (int)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds,
                    ["aliases"] = aliases,
                    ["providers"] = providers,
                    ["usage"] = JsonSerializer.SerializeToNode(usage, ModelHostJson.Wire),
                    ["jobs"] = JsonSerializer.SerializeToNode(jobs, ModelHostJson.Wire),
                }).ConfigureAwait(false);
                return;
            }

            case "/v1/admin/audit":
            {
                var limit = int.TryParse(request.QueryString["limit"], out var parsed) ? Math.Clamp(parsed, 1, 1000) : 100;
                var audit = _service.Store.ListAudit(limit);
                await WriteAdminJsonAsync(response, new JsonObject
                {
                    ["audit"] = JsonSerializer.SerializeToNode(audit, ModelHostJson.Wire),
                }).ConfigureAwait(false);
                return;
            }

            case "/v1/admin/jobs":
            {
                var jobs = _service.Store.ListJobs();
                await WriteAdminJsonAsync(response, new JsonObject
                {
                    ["jobs"] = JsonSerializer.SerializeToNode(jobs, ModelHostJson.Wire),
                }).ConfigureAwait(false);
                return;
            }

            case "/v1/admin/models":
            {
                var repo = new ModelHostModelRepository(_localDataDirectory);
                var models = new JsonArray();
                foreach (var entry in repo.List())
                {
                    var filePath = Path.Combine(repo.ModelsDirectory, entry.FileName);
                    models.Add(new JsonObject
                    {
                        ["id"] = entry.Id,
                        ["fileName"] = entry.FileName,
                        ["sha256"] = entry.Sha256,
                        ["sizeBytes"] = entry.SizeBytes,
                        ["url"] = entry.Url,
                        ["mmprojFileName"] = entry.MmprojFileName,
                        ["exists"] = File.Exists(filePath),
                    });
                }

                await WriteAdminJsonAsync(response, new JsonObject { ["models"] = models }).ConfigureAwait(false);
                return;
            }

            default:
                throw new ModelHostException(ModelHostErrorCodes.BadRequest, $"未知管理路径：{path}", 404);
        }
    }

    private static async Task WriteAdminJsonAsync(HttpListenerResponse response, JsonObject payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        response.StatusCode = 200;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }
}
