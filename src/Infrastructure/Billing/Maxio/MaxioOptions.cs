namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration, bound from the <c>Maxio</c> configuration section.
/// Values are supplied per deployment (user-secrets locally, environment / secret store elsewhere) and are
/// never committed.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> - API key, sent as the HTTP Basic user name.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> - the site subdomain the API base address is derived from.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> - handle of the product family whose products are the subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> - optional. When set it is used verbatim as the API base address and
    /// <see cref="Subdomain"/> is not consulted.
    /// </summary>
    public string? BaseUrl { get; set; }
}
