using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    public bool IsValid(out string? error)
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

        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUri) ||
             (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp)))
        {
            error = "Maxio:BaseUrl must be an absolute HTTP or HTTPS URL when provided.";
            return false;
        }

        error = null;
        return true;
    }
}
