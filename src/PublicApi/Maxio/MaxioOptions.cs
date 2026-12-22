using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Binding target for the "Maxio" configuration section.
/// Values are supplied out-of-band (e.g. .NET user-secrets in development,
/// environment variables / a secret store in production). No credential
/// values are ever committed to the repository.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options class binds to.</summary>
    public const string ConfigSectionName = "Maxio";

    /// <summary>Maxio (Advanced Billing) API key, used as the Basic-Auth username.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (e.g. "my-site"). Used to derive the API base URL when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the Product Family that contains the subscription plans (e.g. "eshop-subscribe").</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim instead of
    /// deriving https://{Subdomain}.chargify.com from the subdomain.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address: the <see cref="BaseUrl"/> override when provided,
    /// otherwise https://{Subdomain}.chargify.com (the Maxio Advanced Billing API host).
    /// </summary>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl) && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var overrideUri))
        {
            return overrideUri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: set '{ConfigSectionName}:BaseUrl' or '{ConfigSectionName}:Subdomain'.");
        }

        return new Uri($"https://{Subdomain.Trim()}.chargify.com");
    }

    /// <summary>
    /// Validates that the minimum required settings are present. Throws a descriptive
    /// <see cref="InvalidOperationException"/> otherwise.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: '{ConfigSectionName}:ApiKey' is missing.");
        }

        // Also validates that a base address can be resolved.
        ResolveBaseUrl();

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: '{ConfigSectionName}:ProductFamilyHandle' is missing.");
        }
    }
}