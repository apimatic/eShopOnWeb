using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri ResolveBaseAddress(string? environment)
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw BillingException.ConfigurationError();
        }

        if (!string.IsNullOrEmpty(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) &&
                address.Scheme is "https" or "http" && address.UserInfo.Length == 0)
            {
                return address;
            }

            throw BillingException.ConfigurationError();
        }

        if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
        {
            throw BillingException.ConfigurationError();
        }

        // The bundled spec's x-server-configuration defines the US and EU site hosts.
        var host = environment?.ToUpperInvariant() switch
        {
            null or "" or "US" => "chargify.com",
            "EU" => "ebilling.maxio.com",
            _ => throw BillingException.ConfigurationError()
        };
        return new Uri($"https://{Subdomain}.{host}");
    }
}
