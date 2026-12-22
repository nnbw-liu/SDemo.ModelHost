using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Storage;

namespace SDemo.ModelHost.Core;

/// <summary>别名解析、ACL、能力检查与模型发现（model-host-protocol.md §2.3 / §3）。</summary>
public sealed class ModelHostService
{
    private readonly ModelHostStore _store;

    public ModelHostService(ModelHostStore store)
    {
        _store = store;
    }

    public ModelHostStore Store => _store;

    public string? Authenticate(string? token) => _store.Authenticate(token);

    public string IssueToken(string appId) => _store.IssueToken(appId);

    public AliasRecord ResolveAlias(string appId, string? aliasId, string requiredCapability)
    {
        if (string.IsNullOrWhiteSpace(aliasId))
        {
            throw ModelHostException.BadRequest("缺少 model 字段。");
        }

        var alias = _store.GetAlias(aliasId);
        if (alias is null || !alias.Enabled)
        {
            throw ModelHostException.UnknownModel($"未知模型别名：{aliasId}");
        }

        if (!_store.IsAliasAllowed(aliasId, appId))
        {
            throw ModelHostException.AclDenied($"app {appId} 无权使用别名 {aliasId}。");
        }

        if (!alias.Capabilities.Contains(requiredCapability, StringComparer.Ordinal))
        {
            throw ModelHostException.Unsupported($"别名 {aliasId} 不支持 {requiredCapability}。");
        }

        return alias;
    }

    public IReadOnlyList<ModelListItem> ListModels(string appId)
    {
        var aliases = _store.ListAliasesForApp(appId);
        var result = new List<ModelListItem>(aliases.Count);
        foreach (var alias in aliases)
        {
            result.Add(new ModelListItem(
                alias.Id,
                "model",
                alias.CreatedAt,
                ModelHostConstants.AppId,
                new ModelSdemoInfo(alias.Capabilities, alias.Backend)));
        }

        return result;
    }

    public void RecordAudit(AuditRecord record) => _store.AddAudit(record);
}
