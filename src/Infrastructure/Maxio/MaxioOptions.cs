using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress(string? environment)
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0
                && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
        }

        if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z"))
            return null;

        // x-server-configuration in maxio-spec/maxio/openapi.yaml
        return environment?.Equals("EU", StringComparison.OrdinalIgnoreCase) == true
            ? new Uri($"https://{Subdomain}.ebilling.maxio.com")
            : new Uri($"https://{Subdomain}.chargify.com");
    }
}
