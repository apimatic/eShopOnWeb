using System;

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
            var normalized = BaseUrl.Trim().TrimEnd('/') + "/";
            return new Uri(normalized, UriKind.Absolute);
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio is not configured. Set Maxio:Subdomain (or provide Maxio:BaseUrl).");
        }

        var environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        var isEu = environment is not null &&
                   environment.Contains("EU", StringComparison.OrdinalIgnoreCase);

        var host = isEu
            ? $"{Subdomain.Trim()}.ebilling.maxio.com"
            : $"{Subdomain.Trim()}.chargify.com";

        return new Uri($"https://{host}/", UriKind.Absolute);
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio is not configured. Set Maxio:ApiKey (from MAXIO_API_KEY or user-secrets).");
        }

        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio is not configured. Set Maxio:Subdomain (from MAXIO_SITE_SUBDOMAIN or user-secrets) or Maxio:BaseUrl.");
        }
    }
}
