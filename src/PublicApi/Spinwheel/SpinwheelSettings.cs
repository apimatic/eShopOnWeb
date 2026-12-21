using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Settings bound from the <c>Spinwheel:</c> configuration section.
/// Values are supplied by configuration (environment variables / user-secrets) and are never
/// hard-coded in the repository.
/// </summary>
public class SpinwheelSettings
{
    public const string ConfigSection = "Spinwheel";

    /// <summary>
    /// The Spinwheel secret key, sent as a Bearer token. Required.
    /// Bound from <c>Spinwheel:ApiKey</c>.
    /// </summary>
    [Required]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Optional override for the Spinwheel "Default" sandbox base URL (<c>Spinwheel:BaseUrl</c>).
    /// When set, it is used verbatim in place of the sandbox default.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional override for the Spinwheel "Secure" sandbox base URL (<c>Spinwheel:SecureBaseUrl</c>).
    /// When set, it is used verbatim in place of the sandbox default.
    /// </summary>
    public string? SecureBaseUrl { get; set; }
}
