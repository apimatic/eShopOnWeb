using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;

/// <summary>
/// Maxio connection settings. Every value is bound from the <c>Maxio</c> configuration
/// section; the site, credentials and catalog handle are deliberately never hard-coded.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Bound from Maxio:ApiKey (sourced from MAXIO_API_KEY).</summary>
    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Bound from Maxio:Subdomain (sourced from MAXIO_SITE_SUBDOMAIN).</summary>
    [Required(AllowEmptyStrings = false)]
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Bound from Maxio:ProductFamilyHandle (sourced from MAXIO_DEFAULT_PRODUCT_FAMILY).</summary>
    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim base-address override. When set it wins over the server template
    /// declared by the Maxio OpenAPI spec (https://{site}.chargify.com).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Base address used by the client, derived from the spec's server template.</summary>
    public string ApiBaseUrl => string.IsNullOrWhiteSpace(BaseUrl)
        ? $"https://{Subdomain}.chargify.com"
        : BaseUrl!.TrimEnd('/');
}
