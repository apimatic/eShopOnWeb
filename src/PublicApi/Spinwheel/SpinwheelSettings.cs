namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Spinwheel configuration, bound from the "Spinwheel" configuration section.
/// The values are supplied through configuration/user-secrets and are never
/// hard-coded. <see cref="BaseUrl"/> and <see cref="SecureBaseUrl"/> are optional
/// overrides; when empty the documented sandbox hosts are used.
/// </summary>
public class SpinwheelSettings
{
    /// <summary>Spinwheel API key, sent as a bearer token. Read from Spinwheel:ApiKey.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Optional override for the standard host. Read from Spinwheel:BaseUrl.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional override for the secure host. Read from Spinwheel:SecureBaseUrl.</summary>
    public string? SecureBaseUrl { get; set; }

    /// <summary>Default standard sandbox host used when <see cref="BaseUrl"/> is not set.</summary>
    public const string DefaultSandboxBaseUrl = "https://sandbox-api.spinwheel.io";

    /// <summary>Default secure sandbox host used when <see cref="SecureBaseUrl"/> is not set.</summary>
    public const string DefaultSandboxSecureBaseUrl = "https://secure-sandbox-api.spinwheel.io";

    /// <summary>The effective standard host, override first, trailing slash trimmed.</summary>
    public string ResolvedBaseUrl =>
        string.IsNullOrWhiteSpace(BaseUrl) ? DefaultSandboxBaseUrl : BaseUrl.TrimEnd('/');

    /// <summary>The effective secure host, override first, trailing slash trimmed.</summary>
    public string ResolvedSecureBaseUrl =>
        string.IsNullOrWhiteSpace(SecureBaseUrl) ? DefaultSandboxSecureBaseUrl : SecureBaseUrl.TrimEnd('/');
}
