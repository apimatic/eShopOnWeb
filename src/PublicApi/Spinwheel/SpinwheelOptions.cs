namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Settings bound from the "Spinwheel:" configuration section.
/// The API key comes from configuration only (user-secrets in development); it is never stored in the repository.
/// </summary>
public class SpinwheelOptions
{
    public const string SectionName = "Spinwheel";

    /// <summary>Spinwheel's documented sandbox host, used when Spinwheel:BaseUrl is not set.</summary>
    public const string SandboxBaseUrl = "https://sandbox-api.spinwheel.io";

    /// <summary>Spinwheel's documented secure sandbox host, used when Spinwheel:SecureBaseUrl is not set.</summary>
    public const string SandboxSecureBaseUrl = "https://secure-sandbox-api.spinwheel.io";

    /// <summary>Spinwheel:ApiKey, sent as "Authorization: Bearer {ApiKey}".</summary>
    public string? ApiKey { get; set; }

    /// <summary>Spinwheel:BaseUrl, an optional override for the standard host, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Spinwheel:SecureBaseUrl, an optional override for the secure host, used verbatim.</summary>
    public string? SecureBaseUrl { get; set; }

    public string EffectiveBaseUrl => string.IsNullOrWhiteSpace(BaseUrl) ? SandboxBaseUrl : BaseUrl;

    public string EffectiveSecureBaseUrl => string.IsNullOrWhiteSpace(SecureBaseUrl) ? SandboxSecureBaseUrl : SecureBaseUrl;
}
