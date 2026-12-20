using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Settings bound from the "Maxio" configuration section. Values come from user-secrets
/// (populated from MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN and MAXIO_DEFAULT_PRODUCT_FAMILY)
/// or from the environment; no values are stored in this repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional full API base address. When set it is used verbatim.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    public bool IsConfigured => GetMissingSettings().Count == 0;

    public List<string> GetMissingSettings()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:Subdomain");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:ProductFamilyHandle");
        return missing;
    }

    /// <summary>
    /// Builds the API root. Maxio documents https://{subdomain}.chargify.com for US sites and
    /// https://{subdomain}.ebilling.maxio.com for EU sites. MAXIO_ENVIRONMENT selects between
    /// them; an explicit Maxio:BaseUrl always wins and is used exactly as provided.
    /// </summary>
    public static string BuildBaseUrl(MaxioSettings settings, string? environment)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            return settings.BaseUrl;
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException($"{SectionName}:Subdomain is required when {SectionName}:BaseUrl is not set.");
        }

        var isEu = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase);
        var host = isEu
            ? $"{settings.Subdomain}.ebilling.maxio.com"
            : $"{settings.Subdomain}.chargify.com";

        return $"https://{host}";
    }
}
