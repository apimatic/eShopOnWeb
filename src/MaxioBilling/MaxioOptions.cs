using System;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section:
///   Maxio:ApiKey               - Maxio API key (secret; never store in the repo)
///   Maxio:Subdomain            - Maxio site subdomain (e.g. the sandbox site handle)
///   Maxio:ProductFamilyHandle  - handle of the product family that contains the plans
///   Maxio:BaseUrl              - optional override used verbatim instead of deriving
///                                the API base address from the subdomain
///   Maxio:Environment          - optional; "US" (default) or "EU"
///   Maxio:PaymentCollectionMethod - optional; defaults to "remittance" so subscriptions
///                                can be created without capturing a card up front
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    public string? Environment { get; set; }

    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>
    /// Resolves the API base address. When <see cref="BaseUrl"/> is set it is used verbatim
    /// (only a trailing slash is normalized); otherwise the address is derived from the
    /// subdomain and environment:
    ///   US: https://{subdomain}.chargify.com
    ///   EU: https://{subdomain}.ebilling.maxio.com
    /// </summary>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new MaxioConfigurationException(
                    $"Maxio:{nameof(BaseUrl)} must be an absolute http(s) address.");
            }

            return uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(uri.AbsoluteUri + "/");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new MaxioConfigurationException(
                $"Maxio configuration is incomplete: set Maxio:{nameof(Subdomain)} or Maxio:{nameof(BaseUrl)}.");
        }

        var host = IsEurope()
            ? $"{Subdomain}.ebilling.maxio.com"
            : $"{Subdomain}.chargify.com";

        return new Uri($"https://{host}/");
    }

    /// <summary>
    /// Validates that the options contain everything required to call the Maxio API.
    /// Throws <see cref="MaxioConfigurationException"/> otherwise.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new MaxioConfigurationException(
                $"Maxio configuration is incomplete: Maxio:{nameof(ApiKey)} is not set.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                $"Maxio configuration is incomplete: Maxio:{nameof(ProductFamilyHandle)} is not set.");
        }

        // Also resolves (and thereby validates) the base address.
        ResolveBaseUri();
    }

    private bool IsEurope() =>
        string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase);
}