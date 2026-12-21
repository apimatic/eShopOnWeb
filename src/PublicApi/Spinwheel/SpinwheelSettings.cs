namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Bound from the "Spinwheel:" configuration section.
/// </summary>
public class SpinwheelSettings
{
    public const string CONFIG_NAME = "Spinwheel";
    public const string DEFAULT_BASE_URL = "https://sandbox-api.spinwheel.io";
    public const string DEFAULT_SECURE_BASE_URL = "https://secure-sandbox-api.spinwheel.io";

    public string? ApiKey { get; set; }

    /// <summary>Optional override of the sandbox address, used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional override of the secure sandbox address, used verbatim when set.</summary>
    public string? SecureBaseUrl { get; set; }
}
