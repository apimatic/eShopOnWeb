using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Settings for the Maxio Advanced Billing integration.
/// Every value comes from configuration (the Maxio section); none are hard-coded.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio:ApiKey — the HTTP Basic user name.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Maxio:Subdomain — the Billing API site subdomain.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Maxio:ProductFamilyHandle — the catalog family that owns the subscribe plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional Maxio:BaseUrl — when set, used verbatim instead of deriving a host from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl!;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is required when Maxio:BaseUrl is not configured.");
        }

        return $"https://{Subdomain}.chargify.com";
    }
}
