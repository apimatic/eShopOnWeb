using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Settings bound from the <c>Maxio</c> configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>API key, sent as the Basic auth user name. Keep it in user-secrets or a vault.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of one built from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional. Hosting region of the site, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Optional. Collection method for new subscriptions. The default bills by invoice, because no
    /// payment details are captured at signup and <c>automatic</c> collection would refuse the signup.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    public IReadOnlyList<string> MissingSettings()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:{nameof(Subdomain)}");
        return missing;
    }

    /// <summary>The API base address, always ending in a slash so that relative paths append to it.</summary>
    /// <exception cref="InvalidOperationException">The settings do not describe a usable address.</exception>
    public Uri ResolveBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? FromSubdomain() : BaseUrl.Trim();
        if (!address.EndsWith('/')) address += "/";

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
        }
        return uri;
    }

    // Server URL templates of the two environments in the Maxio OpenAPI specification.
    private string FromSubdomain()
    {
        var site = Subdomain?.Trim() ?? string.Empty;
        if (!Regex.IsMatch(site, "^[A-Za-z0-9-]+$"))
        {
            throw new InvalidOperationException($"{SectionName}:{nameof(Subdomain)} must be a bare site subdomain.");
        }

        return (Environment?.Trim().ToUpperInvariant()) switch
        {
            null or "" or "US" => $"https://{site}.chargify.com",
            "EU" => $"https://{site}.ebilling.maxio.com",
            _ => throw new InvalidOperationException($"{SectionName}:{nameof(Environment)} must be US or EU.")
        };
    }
}
