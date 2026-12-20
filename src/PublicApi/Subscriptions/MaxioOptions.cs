using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings for the Maxio Advanced Billing integration. Values are bound from the
/// <c>Maxio:</c> configuration section (Development uses .NET user-secrets).
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional absolute base URL override. When present it is used as-is instead of
    /// deriving an address from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException($"Maxio configuration '{SectionName}:ApiKey' is missing.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException($"Maxio configuration '{SectionName}:ProductFamilyHandle' is missing.");
        }

        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio configuration '{SectionName}:Subdomain' is required when '{SectionName}:BaseUrl' is not set.");
        }
    }

    /// <summary>
    /// Returns an absolute base address ending in '/', so relative Billing API paths
    /// (for example <c>subscriptions.json</c>) resolve correctly.
    /// </summary>
    public string GetBaseAddress()
    {
        Validate();

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var configured = BaseUrl.Trim();
            if (!Uri.TryCreate(configured, UriKind.Absolute, out var configuredUri))
            {
                throw new InvalidOperationException($"Maxio configuration '{SectionName}:BaseUrl' must be an absolute URL.");
            }

            return configuredUri.AbsoluteUri.EndsWith('/')
                ? configuredUri.AbsoluteUri
                : configuredUri.AbsoluteUri + "/";
        }

        // Billing API sites are addressed by their subdomain. See the Maxio Billing API
        // "Authentication" documentation. EU-hosted or gateway sites can use BaseUrl.
        return $"https://{Subdomain!.Trim().TrimEnd('/')}.chargify.com/";
    }
}
