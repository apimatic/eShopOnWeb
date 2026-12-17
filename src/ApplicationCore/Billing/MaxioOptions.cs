using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);

    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var configured = BaseUrl.Trim();
            if (!configured.EndsWith("/", StringComparison.Ordinal))
            {
                configured += "/";
            }

            if (!Uri.TryCreate(configured, UriKind.Absolute, out var configuredUri))
            {
                throw new Exceptions.MaxioConfigurationException(
                    "Maxio:BaseUrl must be an absolute URL when configured.");
            }

            return configuredUri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new Exceptions.MaxioConfigurationException(
                "Maxio:Subdomain is required when Maxio:BaseUrl is not configured.");
        }

        var subdomain = Subdomain.Trim();
        if (!Uri.TryCreate($"https://{subdomain}.chargify.com/", UriKind.Absolute, out var derivedUri))
        {
            throw new Exceptions.MaxioConfigurationException(
                "Maxio:Subdomain does not form a valid Maxio Advanced Billing host.");
        }

        return derivedUri;
    }
}
