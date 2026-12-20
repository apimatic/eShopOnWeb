using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
///
/// Values come from the <c>Maxio</c> configuration section. In local development the
/// values are supplied through .NET user-secrets (loaded from MAXIO_* environment
/// variables); nothing is stored in appsettings files or in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Optional environment hint used only when <see cref="BaseUrl"/> is not supplied.
    /// </summary>
    public const string EnvironmentSettingName = "MAXIO_ENVIRONMENT";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional absolute override for the API base address. When present it is used
    /// as-is instead of deriving a Chargify/Maxio host from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && (!string.IsNullOrWhiteSpace(Subdomain) || !string.IsNullOrWhiteSpace(BaseUrl));

    public void EnsureConfigured()
    {
        if (!IsConfigured)
        {
            throw new MaxioConfigurationException(
                "Maxio billing is not configured. Set Maxio:ApiKey, Maxio:ProductFamilyHandle and "
                + "either Maxio:Subdomain or Maxio:BaseUrl in the Maxio configuration section.");
        }
    }

    /// <summary>
    /// Resolves the API base address. An explicit <see cref="BaseUrl"/> always wins;
    /// otherwise the official Advanced Billing host pattern is used for the
    /// configured subdomain (EU hosting uses ebilling.maxio.com, US uses
    /// chargify.com).
    /// </summary>
    public string ResolveBaseAddress(string? environment)
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var configured)
                || (configured.Scheme != Uri.UriSchemeHttps && configured.Scheme != Uri.UriSchemeHttp))
            {
                throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute http or https URL.");
            }

            // AbsoluteUri preserves any path prefix the override supplies.
            return configured.AbsoluteUri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new MaxioConfigurationException("Maxio:Subdomain is required when Maxio:BaseUrl is not set.");
        }

        var isEu = string.Equals(environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
        var host = isEu
            ? $"{Subdomain}.ebilling.maxio.com"
            : $"{Subdomain}.chargify.com";

        return $"https://{host}/";
    }
}
