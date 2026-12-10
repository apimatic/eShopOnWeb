namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. No value is hard-coded:
/// they come from user-secrets or the deployment's configuration providers.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}
