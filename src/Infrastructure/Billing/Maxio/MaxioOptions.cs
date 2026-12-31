using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. When set it is used as the API base address as-is, and <see cref="Subdomain"/> is ignored.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Returns the API base address, or null if the settings do not describe a valid one.
    /// </summary>
    internal Uri? GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            // The trailing slash keeps any path in the override when relative URIs are resolved against it.
            return Uri.TryCreate(BaseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? uri
                : null;
        }

        // Restricted to a single DNS label so a bad value can never send the API key to another host.
        return Regex.IsMatch(Subdomain ?? string.Empty, @"\A[A-Za-z0-9-]+\z")
            ? new Uri($"https://{Subdomain}.chargify.com/")
            : null;
    }
}
