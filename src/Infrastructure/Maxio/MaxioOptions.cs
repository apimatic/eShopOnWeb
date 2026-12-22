using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Options for the Maxio (Advanced Billing) integration, bound from the "Maxio" configuration section.
/// </summary>
/// <remarks>
/// Required keys:
/// <list type="bullet">
/// <item><description><c>Maxio:ApiKey</c> — Maxio site API key (Basic Auth username).</description></item>
/// <item><description><c>Maxio:ProductFamilyHandle</c> — handle of the product family that contains the subscription plans.</description></item>
/// <item><description><c>Maxio:Subdomain</c> — Maxio site subdomain, used to derive the API base URL as
/// <c>https://{subdomain}.chargify.com</c>, unless <c>Maxio:BaseUrl</c> overrides it.</description></item>
/// </list>
/// Optional key:
/// <list type="bullet">
/// <item><description><c>Maxio:BaseUrl</c> — when set, used verbatim as the API base address instead of deriving
/// one from the subdomain (e.g. for EU-hosted sites or API gateways/proxies).</description></item>
/// </list>
/// </remarks>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    /// <summary>
    /// True when the minimum set of settings required to call the Maxio API is present.
    /// </summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        !string.IsNullOrWhiteSpace(ProductFamilyHandle) &&
        (!string.IsNullOrWhiteSpace(BaseUrl) || !string.IsNullOrWhiteSpace(Subdomain));

    /// <summary>
    /// Resolves the API base address: <c>Maxio:BaseUrl</c> when set (verbatim), otherwise
    /// <c>https://{Maxio:Subdomain}.chargify.com</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the options are not sufficiently configured.</exception>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var trimmed = BaseUrl.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException(
                    "Maxio:BaseUrl is not a valid absolute http(s) URL. Clear it to derive the base URL from Maxio:Subdomain instead.");
            }

            // HttpClient treats the BaseAddress as a prefix: ensure it ends with '/' so that
            // relative resource paths (e.g. "customers.json") are appended rather than replace the last segment.
            if (!uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
            {
                uri = new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
            }

            return uri;
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            return new Uri($"https://{Subdomain.Trim()}.chargify.com/");
        }

        throw new InvalidOperationException(
            "Maxio is not configured: set Maxio:BaseUrl or Maxio:Subdomain (and Maxio:ApiKey, Maxio:ProductFamilyHandle).");
    }
}