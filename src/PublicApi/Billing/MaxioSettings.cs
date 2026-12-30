namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section. Nothing here has a default: the values come from
/// configuration (user-secrets locally, the environment provider in a deployment).
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is the API's base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }
}
