using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration.
/// Values are supplied through the Maxio configuration section (user-secrets in development).
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional absolute base URL override. When supplied it is used verbatim instead of
    /// deriving the API address from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:ProductFamilyHandle");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:Subdomain");

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Maxio is not configured. Missing configuration keys: {string.Join(", ", missing)}.");
        }
    }

    /// <summary>
    /// Returns the API base address. Derived from the subdomain as documented by Maxio
    /// (https://{subdomain}.chargify.com) unless BaseUrl was explicitly configured.
    /// </summary>
    public string ResolveBaseUrl()
    {
        Validate();

        return string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain}.chargify.com"
            : BaseUrl;
    }
}
