using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Keep ApiKey in user-secrets or the environment.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used as the API base address instead of one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && (!string.IsNullOrWhiteSpace(BaseUrl) || !string.IsNullOrWhiteSpace(Subdomain));

    public Uri BuildUri(string relativePath)
    {
        // The template is the server URL declared by the Maxio OpenAPI specification.
        var baseAddress = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;

        // Concatenate rather than resolve, so a path prefix on the base address is preserved.
        if (!Uri.TryCreate($"{baseAddress.TrimEnd('/')}/{relativePath}", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new SubscriptionBillingException(BillingFailure.Misconfigured, "Subscription billing is not configured correctly.");
        }

        return uri;
    }
}
