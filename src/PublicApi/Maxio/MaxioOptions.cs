using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioOptions
{
    public const string ConfigurationSection = "Maxio";

    private static readonly Regex SubdomainPattern = new("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public static bool IsValidSubdomain(string? value) =>
        !string.IsNullOrWhiteSpace(value) && SubdomainPattern.IsMatch(value);

    public static bool IsValidBaseUrl(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
         uri.Scheme == Uri.UriSchemeHttps &&
         string.IsNullOrEmpty(uri.UserInfo) &&
         string.IsNullOrEmpty(uri.Query) &&
         string.IsNullOrEmpty(uri.Fragment));

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain}.chargify.com/"
            : BaseUrl.TrimEnd('/') + "/";

        return new Uri(address, UriKind.Absolute);
    }
}
