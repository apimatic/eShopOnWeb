namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Settings read from the <c>Spinwheel:</c> configuration section.
/// <c>Spinwheel:ApiKey</c> is required (keep it in user-secrets or the environment, never in appsettings).
/// <c>Spinwheel:BaseUrl</c> and <c>Spinwheel:SecureBaseUrl</c> are optional; when set they are used
/// verbatim in place of the Spinwheel sandbox standard and secure hosts.
/// </summary>
public class SpinwheelOptions
{
    public const string SectionName = "Spinwheel";

    /// <summary>Spinwheel's documented sandbox standard host, used when <see cref="BaseUrl"/> is not set.</summary>
    public const string SandboxBaseUrl = "https://sandbox-api.spinwheel.io";

    /// <summary>Spinwheel's documented sandbox secure host, used when <see cref="SecureBaseUrl"/> is not set.</summary>
    public const string SandboxSecureBaseUrl = "https://secure-sandbox-api.spinwheel.io";

    public string? ApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public string? SecureBaseUrl { get; set; }

    public string EffectiveBaseUrl => string.IsNullOrWhiteSpace(BaseUrl) ? SandboxBaseUrl : BaseUrl;
    public string EffectiveSecureBaseUrl => string.IsNullOrWhiteSpace(SecureBaseUrl) ? SandboxSecureBaseUrl : SecureBaseUrl;
}
