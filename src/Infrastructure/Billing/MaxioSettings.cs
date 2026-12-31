namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>The <c>Maxio</c> configuration section. Supply the API key from user-secrets or a vault, never from a file in the repository.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site name: <c>acme</c> for https://acme.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address as given, instead of the one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }
}
