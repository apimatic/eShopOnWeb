using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl;
        }

        return $"https://{Subdomain}.chargify.com";
    }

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

        if (!Uri.TryCreate(GetBaseUrl(), UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            error = "Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
