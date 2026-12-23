namespace SDemo.ModelHost.Contracts;

/// <summary>ModelHost 的全局常量。线协议取自 docs/contracts/model-host-protocol.md v0.1。</summary>
public static class ModelHostConstants
{
    public const string AppId = "sdemo.modelhost";
    public const string DisplayName = "模型网关";
    public const string AppVersion = "0.1.0";
    public const int ProtocolVersion = 1;

    public const string HealthPath = "/v1/health";
    public const string ModelsPath = "/v1/models";
    public const string ChatCompletionsPath = "/v1/chat/completions";
    public const string EmbeddingsPath = "/v1/embeddings";
    public const string AudioTranscriptionsPath = "/v1/audio/transcriptions";
    public const string AudioSpeechPath = "/v1/audio/speech";
    public const string RerankPath = "/v1/ext/rerank";
    public const string AsrStreamPath = "/v1/ext/asr/stream";


    public const string RequestIdHeader = "X-SDemo-Request-Id";
    public const string CloudConsentHeader = "X-SDemo-Cloud-Consent";
    public const string CloudConsentConfirmed = "confirmed";
    public const string AuthorizationHeader = "Authorization";

    public const string BackendLocal = "local";
    public const string BackendCloud = "cloud";

    public const string CapabilityChat = "chat";
    public const string CapabilityEmbedding = "embedding";
    public const string CapabilityRerank = "rerank";
    public const string CapabilityAsr = "asr";
    public const string CapabilitySpeech = "speech";
    public const string CapabilityVision = "vision";

    /// <summary>默认同步请求体上限（16 MB）。</summary>
    public const int MaxRequestBytes = 16 * 1024 * 1024;

    /// <summary>同步音频转写请求体上限（100 MB，protocol §4.3）。</summary>
    public const int MaxAudioRequestBytes = 100 * 1024 * 1024;

    public const string LocalModeChat = "chat";
    public const string LocalModeEmbedding = "embedding";
    public const string LocalModeRerank = "rerank";
    public const string LocalModeAsr = "asr";
    public const string LocalModeTts = "tts";

    public static readonly string[] LocalModes =
    [
        LocalModeChat,
        LocalModeEmbedding,
        LocalModeRerank,
        LocalModeAsr,
        LocalModeTts,
    ];

    /// <summary>默认本地推理启动等待（120 秒；大模型冷启动可能较慢）。</summary>
    public const int DefaultStartupTimeoutMs = 120_000;

    /// <summary>首次启动签发 token 的应用白名单。</summary>
    public static readonly string[] ProvisionedApps =
    [
        "sdemo.agent",
        "sdemo.planner",
        "sdemo.meeting",
        "sdemo.kb",
    ];

    public static readonly string[] AllCapabilities =
    [
        CapabilityChat,
        CapabilityEmbedding,
        CapabilityRerank,
        CapabilityAsr,
        CapabilitySpeech,
        CapabilityVision,
    ];

    public static readonly string[] ProvisionedAppNames = ProvisionedApps;
}
