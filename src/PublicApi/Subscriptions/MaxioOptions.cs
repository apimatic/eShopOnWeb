using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioOptions
{
    public const string ConfigurationSection = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public bool HasRequiredSettings =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        !string.IsNullOrWhiteSpace(Subdomain) &&
        !string.IsNullOrWhiteSpace(ProductFamilyHandle);

    public bool HasValidBaseUri
    {
        get
        {
            try
            {
                return GetBaseUri().IsAbsoluteUri;
            }
            catch (UriFormatException)
            {
                return false;
            }
        }
    }

    public Uri GetBaseUri()
    {
        var environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        var host = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? $"{Subdomain}.ebilling.maxio.com"
            : $"{Subdomain}.chargify.com";
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{host}/" : BaseUrl!;

        if (!address.EndsWith("/", StringComparison.Ordinal))
        {
            address += "/";
        }

        return new Uri(address, UriKind.Absolute);
    }
}
