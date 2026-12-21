using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// Settings bound from the <c>Spinwheel</c> configuration section. The values are never written into
/// any repository file: <see cref="ApiKey"/> is loaded from the <c>SPINWHEEL_API_KEY</c> environment
/// variable into .NET user-secrets as <c>Spinwheel:ApiKey</c>.
/// </summary>
public class SpinwheelSettings
{
    /// <summary>The Spinwheel secret key, sent as a bearer token. Required — the host refuses to start without it.</summary>
    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Optional override for the Default server group's sandbox base URL; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional override for the Secure server group's sandbox base URL; used verbatim when set.</summary>
    public string? SecureBaseUrl { get; set; }
}
