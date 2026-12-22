using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio (Chargify) Advanced Billing integration.
/// Bound from the "Maxio" configuration section:
///   Maxio:ApiKey              - Billing API key (secret; supply via user-secrets or environment, never in the repo)
///   Maxio:Subdomain           - Billing API site subdomain
///   Maxio:ProductFamilyHandle - Handle of the product family that contains the subscription plans
///   Maxio:BaseUrl             - Optional override; when set, used verbatim instead of deriving from the subdomain
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> when set, otherwise derived from <see cref="Subdomain"/>.
    /// </summary>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return new Uri(BaseUrl.TrimEnd('/') + "/");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: set '{SectionName}:Subdomain' or '{SectionName}:BaseUrl'.");
        }

        // US environment hosts live at https://{subdomain}.chargify.com (see Billing API authentication docs).
        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}