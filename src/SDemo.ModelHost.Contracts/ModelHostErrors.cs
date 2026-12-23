namespace SDemo.ModelHost.Contracts;

/// <summary>协议错误码（model-host-protocol.md §7）。</summary>
public static class ModelHostErrorCodes
{
    public const string BadRequest = "MODELHOST_BAD_REQUEST";
    public const string UnsupportedFeature = "MODELHOST_UNSUPPORTED_FEATURE";
    public const string AuthFailed = "MODELHOST_AUTH_FAILED";
    public const string AclDenied = "MODELHOST_ACL_DENIED";
    public const string ConsentRequired = "MODELHOST_CONSENT_REQUIRED";
    public const string UnknownModel = "MODELHOST_UNKNOWN_MODEL";
    public const string JobNotFound = "MODELHOST_JOB_NOT_FOUND";
    public const string PayloadTooLarge = "MODELHOST_PAYLOAD_TOO_LARGE";
    public const string RateLimited = "MODELHOST_RATE_LIMITED";
    public const string QuotaExceeded = "MODELHOST_QUOTA_EXCEEDED";
    public const string Busy = "MODELHOST_BUSY";
    public const string NotImplemented = "MODELHOST_NOT_IMPLEMENTED";
    public const string BackendError = "MODELHOST_BACKEND_ERROR";
    public const string BackendUnavailable = "MODELHOST_BACKEND_UNAVAILABLE";
    public const string Timeout = "MODELHOST_TIMEOUT";
}

/// <summary>契约级异常。Host 统一映射为 OpenAI 错误信封。</summary>
public sealed class ModelHostException : Exception
{
    public ModelHostException(string code, string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        StatusCode = statusCode ?? StatusFor(code);
    }

    public string Code { get; }

    public int StatusCode { get; }

    public static ModelHostException BadRequest(string message) => new(ModelHostErrorCodes.BadRequest, message);

    public static ModelHostException Unsupported(string message) => new(ModelHostErrorCodes.UnsupportedFeature, message);

    public static ModelHostException AuthFailed(string message) => new(ModelHostErrorCodes.AuthFailed, message);

    public static ModelHostException AclDenied(string message) => new(ModelHostErrorCodes.AclDenied, message);

    public static ModelHostException ConsentRequired(string message) => new(ModelHostErrorCodes.ConsentRequired, message);

    public static ModelHostException UnknownModel(string message) => new(ModelHostErrorCodes.UnknownModel, message);

    public static ModelHostException PayloadTooLarge(string message) => new(ModelHostErrorCodes.PayloadTooLarge, message);

    public static ModelHostException NotImplemented(string message) => new(ModelHostErrorCodes.NotImplemented, message);

    public static ModelHostException Busy(string message) => new(ModelHostErrorCodes.Busy, message);

    public static ModelHostException BackendError(string message, Exception? inner = null) =>
        new(ModelHostErrorCodes.BackendError, message, inner: inner);

    public static ModelHostException BackendUnavailable(string message, Exception? inner = null) =>
        new(ModelHostErrorCodes.BackendUnavailable, message, inner: inner);

    public static ModelHostException Timeout(string message, Exception? inner = null) =>
        new(ModelHostErrorCodes.Timeout, message, inner: inner);

    public static int StatusFor(string code) => code switch
    {
        ModelHostErrorCodes.BadRequest => 400,
        ModelHostErrorCodes.UnsupportedFeature => 400,
        ModelHostErrorCodes.AuthFailed => 401,
        ModelHostErrorCodes.AclDenied => 403,
        ModelHostErrorCodes.ConsentRequired => 403,
        ModelHostErrorCodes.UnknownModel => 404,
        ModelHostErrorCodes.JobNotFound => 404,
        ModelHostErrorCodes.PayloadTooLarge => 413,
        ModelHostErrorCodes.RateLimited => 429,
        ModelHostErrorCodes.QuotaExceeded => 429,
        ModelHostErrorCodes.Busy => 429,
        ModelHostErrorCodes.NotImplemented => 501,
        ModelHostErrorCodes.BackendError => 502,
        ModelHostErrorCodes.BackendUnavailable => 503,
        ModelHostErrorCodes.Timeout => 504,
        _ => 500,
    };

    public static string TypeFor(string code) => code switch
    {
        ModelHostErrorCodes.AuthFailed => "authentication_error",
        ModelHostErrorCodes.AclDenied or ModelHostErrorCodes.ConsentRequired => "permission_error",
        ModelHostErrorCodes.RateLimited or ModelHostErrorCodes.QuotaExceeded or ModelHostErrorCodes.Busy => "rate_limit_error",
        ModelHostErrorCodes.BackendError or ModelHostErrorCodes.BackendUnavailable or ModelHostErrorCodes.Timeout => "server_error",
        _ => "invalid_request_error",
    };
}
