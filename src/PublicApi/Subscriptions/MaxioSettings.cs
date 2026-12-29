namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio" configuration section. Nothing here has a default value:
/// every deployment supplies its own (user-secrets / environment / secret store).
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (HTTP Basic username). Secret: never put in appsettings*.json.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain. Needed only when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this app offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}
