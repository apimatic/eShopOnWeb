namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section. No value is ever hard-coded.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (use user-secrets / environment, never source control).</summary>
    public string? ApiKey { get; set; }
    /// <summary>Maxio site subdomain; used to derive the API address unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }
    /// <summary>Handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioSettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.ProductFamilyHandle)
        && (!string.IsNullOrWhiteSpace(s.BaseUrl) || !string.IsNullOrWhiteSpace(s.Subdomain));
}
