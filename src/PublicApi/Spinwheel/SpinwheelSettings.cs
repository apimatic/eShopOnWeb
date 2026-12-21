namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// The <c>Spinwheel:</c> configuration section. No value is hard-coded: the API key comes from
/// configuration (user-secrets in development), and the two base URLs are optional overrides of the
/// SDK's sandbox addresses, used verbatim when set.
/// </summary>
public sealed class SpinwheelSettings
{
    public const string SectionName = "Spinwheel";

    /// <summary><c>Spinwheel:ApiKey</c> — the Spinwheel secret key, sent as the bearer token.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Spinwheel:BaseUrl</c> — replaces the standard sandbox host when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Spinwheel:SecureBaseUrl</c> — replaces the secure sandbox host when set.</summary>
    public string? SecureBaseUrl { get; set; }
}
