using System;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings of the "Maxio" configuration section. Values come from user secrets, environment
/// variables (Maxio__ApiKey, ...) or a key vault; none are built into the application.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    private static readonly Regex SubdomainPattern = new("^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$", RegexOptions.Compiled);

    public string? ApiKey { get; init; }

    public string? Subdomain { get; init; }

    public string? ProductFamilyHandle { get; init; }

    /// <summary>Optional. Used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; init; }

    public static MaxioOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        return new MaxioOptions
        {
            ApiKey = section[nameof(ApiKey)],
            Subdomain = section[nameof(Subdomain)],
            ProductFamilyHandle = section[nameof(ProductFamilyHandle)],
            BaseUrl = section[nameof(BaseUrl)]
        };
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && ResolveBaseAddress() is not null;

    /// <summary>
    /// The API base address, always ending in "/" so relative request paths append to it.
    /// Null when neither a valid BaseUrl nor a valid Subdomain is set. Sites hosted outside the
    /// default US environment must set BaseUrl.
    /// </summary>
    public Uri? ResolveBaseAddress()
    {
        string url;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            url = BaseUrl;
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain) && SubdomainPattern.IsMatch(Subdomain))
        {
            url = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            return null;
        }

        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }
}
