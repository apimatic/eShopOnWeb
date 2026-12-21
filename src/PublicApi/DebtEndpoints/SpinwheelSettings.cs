namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Settings read from the "Spinwheel:" configuration section.
/// </summary>
public class SpinwheelSettings
{
    public const string SECTION_NAME = "Spinwheel";

    /// <summary>Spinwheel:ApiKey - bearer secret for the Spinwheel API.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Spinwheel:BaseUrl - optional override of the standard sandbox host.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Spinwheel:SecureBaseUrl - optional override of the secure sandbox host.</summary>
    public string? SecureBaseUrl { get; set; }
}
