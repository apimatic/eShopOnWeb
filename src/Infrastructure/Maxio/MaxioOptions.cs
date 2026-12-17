using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public Uri GetBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var configured = BaseUrl.Trim();
            if (!configured.EndsWith("/", StringComparison.Ordinal))
            {
                configured += "/";
            }

            if (!Uri.TryCreate(configured, UriKind.Absolute, out var configuredUri)
                || (configuredUri.Scheme != Uri.UriSchemeHttp && configuredUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new BillingConfigurationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.");
            }

            return configuredUri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new BillingConfigurationException("Maxio:Subdomain is not configured and Maxio:BaseUrl is not set.");
        }

        var subdomain = Subdomain.Trim().TrimEnd('.');
        return new Uri($"https://{subdomain}.chargify.com/", UriKind.Absolute);
    }
}
