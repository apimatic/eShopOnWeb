using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Values are supplied by the Maxio: configuration section (user-secrets in development).
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim override for the API base address. When empty, the address is
    /// derived from <see cref="Subdomain"/> using the documented https://{subdomain}.chargify.com form.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri CreateBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var configured) ||
                (configured.Scheme != Uri.UriSchemeHttps && configured.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute HTTP(S) URL.");
            }

            // Preserve the configured address verbatim; only normalize the trailing separator
            // so relative API paths append to it instead of replacing its final segment.
            return new Uri(configured.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException($"{SectionName}:Subdomain (or {SectionName}:BaseUrl) is required.");
        }

        return new Uri($"https://{Subdomain.Trim().ToLowerInvariant()}.chargify.com/", UriKind.Absolute);
    }
}
