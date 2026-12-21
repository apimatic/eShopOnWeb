using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Configuration for Maxio Advanced Billing. Values come from the Maxio: section
/// (environment variables are projected into it by the host/user-secrets); none
/// of the values live in this repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string Subdomain { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }

    public void ValidateOrThrow()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:Subdomain");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:ProductFamilyHandle");

        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute URL.");
        }

        if (missing.Count > 0)
        {
            // Names only — never values, lengths, or prefixes.
            throw new InvalidOperationException(
                $"Maxio billing is not configured: {string.Join(", ", missing)} must be set " +
                "(environment variables MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN / MAXIO_DEFAULT_PRODUCT_FAMILY " +
                "or .NET user-secrets).");
        }
    }
}
