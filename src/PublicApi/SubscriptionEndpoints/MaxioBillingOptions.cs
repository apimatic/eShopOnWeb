using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioBillingOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetApiBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
            {
                throw new InvalidOperationException("Maxio:Subdomain is required when Maxio:BaseUrl is not configured.");
            }

            var environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
            var host = environment?.Trim().ToUpperInvariant() switch
            {
                "US" => $"{Subdomain}.chargify.com",
                "EU" => $"{Subdomain}.ebilling.maxio.com",
                _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must be US or EU when Maxio:BaseUrl is not configured.")
            };

            return new Uri($"https://{host}/", UriKind.Absolute);
        }

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseAddress) ||
            (baseAddress.Scheme != Uri.UriSchemeHttps && baseAddress.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.");
        }

        var normalized = BaseUrl.EndsWith("/", StringComparison.Ordinal) ? BaseUrl : BaseUrl + "/";
        return new Uri(normalized, UriKind.Absolute);
    }
}
