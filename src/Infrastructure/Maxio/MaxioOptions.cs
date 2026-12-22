using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration.
/// Bound from the "Maxio" configuration section:
///   Maxio:ApiKey              - Maxio site API key (secret; keep out of source control, e.g. user-secrets)
///   Maxio:Subdomain           - Maxio site subdomain (e.g. "my-site" for https://my-site.chargify.com)
///   Maxio:BaseUrl             - optional; when set, used verbatim as the API base address
///                               instead of deriving one from the subdomain
///   Maxio:ProductFamilyHandle - handle of the Maxio product family that contains the subscription plans
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? BaseUrl { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> when set, otherwise
    /// derived from <see cref="Subdomain"/> (https://{subdomain}.chargify.com).
    /// </summary>
    public Uri ResolveBaseUri()
    {
        Validate();

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return new Uri(BaseUrl!);
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new MaxioNotConfiguredException(
                $"Maxio configuration is incomplete: '{SectionName}:ApiKey' is not set. " +
                "Provide it via user-secrets or the MAXIO_API_KEY-backed configuration source.");
        }

        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new MaxioNotConfiguredException(
                $"Maxio configuration is incomplete: neither '{SectionName}:BaseUrl' nor '{SectionName}:Subdomain' is set.");
        }
    }
}