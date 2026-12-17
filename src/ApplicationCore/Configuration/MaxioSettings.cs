using System;

namespace Microsoft.eShopWeb.ApplicationCore.Configuration;

public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetApiBaseUri()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var normalized = BaseUrl.Trim();
            if (!normalized.EndsWith("/", StringComparison.Ordinal))
            {
                normalized += "/";
            }

            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var configuredBaseUri))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URI.");
            }

            return configuredBaseUri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        }

        var subdomain = Subdomain.Trim();
        if (!Uri.TryCreate($"https://{subdomain}.chargify.com/", UriKind.Absolute, out var derivedBaseUri))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not a valid subdomain.");
        }

        return derivedBaseUri;
    }

    public string GetProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        return ProductFamilyHandle.Trim();
    }
}
