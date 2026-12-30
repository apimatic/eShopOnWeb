using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioBillingSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public bool IsValid(out string error)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            error = "Maxio:ApiKey is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            error = "Maxio:Subdomain is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            error = "Maxio:ProductFamilyHandle is required.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            error = "Maxio:BaseUrl must be an absolute URL when configured.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
