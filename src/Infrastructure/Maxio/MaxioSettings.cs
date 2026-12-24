using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Strongly typed settings bound from the "Maxio" configuration section.
/// Values are supplied by environment variables (loaded into user-secrets in
/// development) - no site credentials or product-family handles are hard-coded
/// here.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// The seeded plan used when a subscribe request does not name a plan.
    /// If the configured catalog does not contain it, the first available plan
    /// is used instead so the same build works against another site.
    /// </summary>
    public const string DefaultPlanHandle = "eshop-pro";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public string? GetValidationError()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            return "Maxio:ApiKey is not configured.";
        }

        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            return "Maxio:Subdomain (or Maxio:BaseUrl) is not configured.";
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            return "Maxio:ProductFamilyHandle is not configured.";
        }

        return null;
    }

    /// <summary>
    /// Builds the API base address. Maxio:BaseUrl, when set, is used verbatim
    /// (normalised only with a trailing slash so relative paths resolve
    /// correctly); otherwise the address is derived from the site subdomain
    /// using the server template from the Maxio OpenAPI specification.
    /// </summary>
    public Uri GetBaseAddress()
    {
        var validationError = GetValidationError();
        if (validationError is not null)
        {
            throw new MaxioNotConfiguredException(validationError);
        }

        var baseUrl = !string.IsNullOrWhiteSpace(BaseUrl)
            ? BaseUrl.Trim()
            : $"https://{Subdomain!.Trim()}.chargify.com";

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new MaxioNotConfiguredException($"Maxio:BaseUrl '{baseUrl}' is not a valid absolute HTTP(S) URL.");
        }

        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }
}