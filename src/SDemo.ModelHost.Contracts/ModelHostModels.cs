using System.Text.Json.Serialization;

namespace SDemo.ModelHost.Contracts;

/// <summary>一条别名配置（本地引擎或云端 Provider）。</summary>
public sealed record AliasRecord(
    string Id,
    string[] Capabilities,
    string Backend,
    bool Enabled,
    string? Description,
    string? LocalRuntime,
    string? LocalModelPath,
    string? LocalRuntimeDirectory,
    string? LocalDevice,
    string? LocalOpenVinoDevice,
    int? LocalContextSize,
    int? LocalGpuLayers,
    string? LocalMode,
    string? LocalMmprojPath,
    string? LocalPooling,
    string? LocalTtsLang,
    string? LocalTtsVoice,
    string? ProviderId,
    string? UpstreamModel,
    int TimeoutSeconds,
    long CreatedAt);

public sealed record ProviderRecord(
    string Id,
    string DisplayName,
    string BaseUrl,
    string? ApiKeySecretName,
    string Kind,
    bool Enabled,
    int TimeoutSeconds,
    long CreatedAt);

public sealed record LocalAliasInput(
    string Id,
    string ModelPath,
    string RuntimeDirectory,
    string? Device,
    string? OpenVinoDevice,
    int ContextSize,
    int GpuLayers,
    string[] Capabilities,
    string[] AllowedApps,
    string? Description,
    int TimeoutSeconds,
    string? Mode = null,
    string? MmprojPath = null,
    string? Pooling = null,
    string? TtsLang = null,
    string? TtsVoice = null);

public sealed record CloudAliasInput(
    string Id,
    string ProviderId,
    string UpstreamModel,
    string[] Capabilities,
    string[] AllowedApps,
    string? Description,
    int TimeoutSeconds);

public sealed record ProviderInput(
    string Id,
    string DisplayName,
    string BaseUrl,
    string? ApiKeySecretName,
    string[] Capabilities,
    bool Enabled,
    int TimeoutSeconds,
    string? Kind = null);

public static class ModelHostProviderKinds
{
    public const string OpenAiCompatible = "openai-compatible";
    public const string DeepSeekAsr = "deepseek-asr";
    public const string VolcAsr = "volc-asr";

    public static readonly string[] All = [OpenAiCompatible, DeepSeekAsr, VolcAsr];
}

public sealed record AuditRecord(
    string RequestId,
    string AppId,
    string? AliasId,
    string? Backend,
    string? UpstreamModel,
    bool IsCloud,
    bool Consent,
    string Status,
    string? ErrorCode,
    int? PromptTokens,
    int? CompletionTokens,
    int? TotalTokens,
    double? AudioSeconds,
    double? CostCny,
    long BytesIn,
    long BytesOut,
    long DurationMs,
    string CreatedAt);

/// <summary>统一错误信封（protocol §7）。</summary>
public sealed record ErrorEnvelope(string ErrorMessage, string? ErrorType, string? Param, string ErrorCode)
{
    public static object Create(string code, string message) => new
    {
        error = new
        {
            message,
            type = ModelHostException.TypeFor(code),
            param = (string?)null,
            code,
        },
    };
}

/// <summary>OpenAI list 形状的模型条目（附加 sdemo 字段）。</summary>
public sealed record ModelListItem(
    string Id,
    string Object,
    long Created,
    [property: JsonPropertyName("owned_by")] string OwnedBy,
    [property: JsonPropertyName("sdemo")] ModelSdemoInfo Sdemo);

public sealed record ModelSdemoInfo(string[] Capabilities, string Backend);

public sealed record UsageSummaryRow(
    string AppId,
    string? AliasId,
    long Calls,
    long PromptTokens,
    long CompletionTokens,
    long TotalTokens,
    double AudioSeconds,
    long BytesIn,
    long BytesOut,
    double? CostCny);

public static class ModelHostIds
{
    public static string NewRequestId() => Guid.CreateVersion7().ToString("D");

    public static string NewToken() =>
        Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public static bool IsValidAliasId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 || value[0] is < 'a' or > 'z' && value[0] is < '0' or > '9')
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
