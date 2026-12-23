using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section. Supply secrets through user-secrets or
/// environment variables, never through files under source control.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. When set it is used as the API base address instead of one derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri ResolveBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl;
        }
        else
        {
            address = $"https://{Require(Subdomain, nameof(Subdomain))}.chargify.com";
        }

        // Without a trailing slash, relative resolution would drop the last path segment of the address.
        if (!address.EndsWith('/')) address += "/";

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw NotConfigured($"'{SectionName}:{nameof(BaseUrl)}' or '{SectionName}:{nameof(Subdomain)}' is not a valid address.");
        }

        return uri;
    }

    public string RequireApiKey() => Require(ApiKey, nameof(ApiKey));

    public string RequireProductFamilyHandle() => Require(ProductFamilyHandle, nameof(ProductFamilyHandle));

    private static string Require(string? value, string key) =>
        string.IsNullOrWhiteSpace(value) ? throw NotConfigured($"'{SectionName}:{key}' is not set.") : value.Trim();

    private static BillingException NotConfigured(string detail) =>
        new(BillingErrorKind.NotConfigured, "Subscription billing is not configured.",
            innerException: new InvalidOperationException(detail));
}
