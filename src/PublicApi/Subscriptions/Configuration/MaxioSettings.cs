using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Configuration;

/// <summary>
/// Settings for the Maxio Advanced Billing integration.
/// Values are bound from the "Maxio" configuration section; secrets are supplied
/// through .NET user secrets (or the corresponding Maxio__* environment variables).
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional. When set, this address is used verbatim instead of deriving
    /// https://{subdomain}.chargify.com from <see cref="Subdomain"/>.
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    public string ApiBaseUrl
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(BaseUrl))
            {
                // Preserve any path prefix in the override; HttpClient resolves
                // relative request paths against this base address.
                return BaseUrl.EndsWith('/') ? BaseUrl : BaseUrl + "/";
            }

            return $"https://{Subdomain.Trim()}.chargify.com";
        }
    }

    public bool IsValid()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                   && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
        }

        return !string.IsNullOrWhiteSpace(Subdomain)
               && Subdomain.IndexOfAny(new[] { '/', ':', ' ', '@' }) < 0;
    }
}
