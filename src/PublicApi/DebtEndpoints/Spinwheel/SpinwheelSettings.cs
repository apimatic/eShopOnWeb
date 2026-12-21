namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// Strongly-typed Spinwheel configuration, bound from the "Spinwheel" configuration section.
/// Only the key/base-url names are referenced here; no values are hard-coded.
/// </summary>
public class SpinwheelSettings
{
    /// <summary>The Spinwheel API key, sent as a bearer token. Read from <c>Spinwheel:ApiKey</c>.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Optional override for the standard host. Read from <c>Spinwheel:BaseUrl</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional override for the secure host. Read from <c>Spinwheel:SecureBaseUrl</c>.</summary>
    public string? SecureBaseUrl { get; set; }

    /// <summary>Sandbox standard host, used when <see cref="BaseUrl"/> is not supplied.</summary>
    public const string SandboxBaseUrl = "https://sandbox-api.spinwheel.io";

    /// <summary>Sandbox secure host, used when <see cref="SecureBaseUrl"/> is not supplied.</summary>
    public const string SandboxSecureBaseUrl = "https://secure-sandbox-api.spinwheel.io";

    /// <summary>
    /// The standard host to call: the <c>Spinwheel:BaseUrl</c> override verbatim when set,
    /// otherwise the sandbox standard host.
    /// </summary>
    public string ResolvedBaseUrl =>
        string.IsNullOrWhiteSpace(BaseUrl) ? SandboxBaseUrl : BaseUrl.TrimEnd('/');

    /// <summary>
    /// The secure host to call: the <c>Spinwheel:SecureBaseUrl</c> override verbatim when set,
    /// otherwise the sandbox secure host.
    /// </summary>
    public string ResolvedSecureBaseUrl =>
        string.IsNullOrWhiteSpace(SecureBaseUrl) ? SandboxSecureBaseUrl : SecureBaseUrl.TrimEnd('/');
}
