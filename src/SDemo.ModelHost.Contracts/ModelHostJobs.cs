namespace SDemo.ModelHost.Contracts;

public static class ModelHostJobKinds
{
    public const string AudioTranscription = "audio.transcription";
    public const string ChatCompletions = "chat.completions";
}

public static class ModelHostJobStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsTerminal(string status) =>
        status is Succeeded or Failed or Cancelled;
}

public sealed record JobRecord(
    string Id,
    string AppId,
    string Kind,
    string AliasId,
    string Status,
    double? Progress,
    string? ErrorCode,
    string? ErrorMessage,
    string? InputPath,
    string? ResultPath,
    string? IdempotencyKey,
    bool IsCloud,
    bool Consent,
    string? UpstreamModel,
    int? PromptTokens,
    int? CompletionTokens,
    int? TotalTokens,
    double? AudioSeconds,
    long DurationMs,
    string CreatedAt,
    string UpdatedAt,
    string? ExpiresAt);
