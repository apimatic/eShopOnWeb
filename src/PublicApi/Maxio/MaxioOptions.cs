using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Configure Maxio:ApiKey.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException("Configure Maxio:ProductFamilyHandle.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var configuredBaseUrl) ||
                configuredBaseUrl.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL.");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(Subdomain) ||
            !Uri.TryCreate($"https://{Subdomain}.chargify.com/", UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Configure Maxio:Subdomain or Maxio:BaseUrl.");
        }
    }
}
