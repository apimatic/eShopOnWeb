using System;

namespace Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;

    public bool TryGetBaseUri(out Uri? baseUri)
    {
        baseUri = null;

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var explicitBaseUrl = BaseUrl.Trim();
            if (!explicitBaseUrl.EndsWith('/'))
            {
                explicitBaseUrl += "/";
            }

            if (Uri.TryCreate(explicitBaseUrl, UriKind.Absolute, out var parsedExplicitUri))
            {
                baseUri = parsedExplicitUri;
                return true;
            }

            return false;
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            var host = Subdomain.Trim();
            if (Uri.TryCreate($"https://{host}.chargify.com/", UriKind.Absolute, out var derivedUri))
            {
                baseUri = derivedUri;
                return true;
            }
        }

        return false;
    }
}
