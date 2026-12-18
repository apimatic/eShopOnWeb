using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
        {
            throw new InvalidOperationException("Maxio:Subdomain or Maxio:BaseUrl is not configured.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }
    }

    public Uri GetBaseUri()
    {
        EnsureConfigured();

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var configuredBaseUrl = BaseUrl.Trim();
            if (!configuredBaseUrl.EndsWith('/'))
            {
                configuredBaseUrl += "/";
            }

            if (!Uri.TryCreate(configuredBaseUrl, UriKind.Absolute, out var overrideUri))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL.");
            }

            return overrideUri;
        }

        var subdomain = Subdomain.Trim();
        if (!Uri.TryCreate($"https://{subdomain}.chargify.com/", UriKind.Absolute, out var derivedUri))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not a valid site subdomain.");
        }

        return derivedUri;
    }
}
