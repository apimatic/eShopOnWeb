using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Values come from
/// environment variables loaded into user-secrets (or an equivalent secret store);
/// none of them are hard-coded or committed.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; init; } = string.Empty;
    public string Subdomain { get; init; } = string.Empty;
    public string ProductFamilyHandle { get; init; } = string.Empty;

    /// <summary>Optional verbatim base-URL override; when blank the subdomain is used.</summary>
    public string? BaseUrl { get; init; }

    public static void Validate(MaxioSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it from MAXIO_API_KEY in the secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it from MAXIO_SITE_SUBDOMAIN in the secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it from MAXIO_DEFAULT_PRODUCT_FAMILY in the secret store before starting the app.");
        }
    }
}
