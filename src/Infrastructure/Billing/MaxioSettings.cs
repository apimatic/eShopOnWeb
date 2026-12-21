using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Bound from the Maxio: configuration section (user-secrets in development).
/// No values are stored in source control.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional absolute override; when present it is used verbatim instead of deriving a URL.</summary>
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException($"{SectionName}:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle) || !IsSafeHandle(ProductFamilyHandle))
        {
            throw new InvalidOperationException($"{SectionName}:ProductFamilyHandle is not configured or is invalid.");
        }

        _ = ResolveBaseAddress();
    }

    public string ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var configured)
                || (configured.Scheme != Uri.UriSchemeHttps
                    && !(configured.Scheme == Uri.UriSchemeHttp && configured.IsLoopback)))
            {
                throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute https URL.");
            }

            return configured.AbsoluteUri.EndsWith('/')
                ? configured.AbsoluteUri
                : configured.AbsoluteUri + "/";
        }

        // Billing API US sites are hosted at https://{subdomain}.chargify.com.
        // EU or gateway hosts can be supplied through Maxio:BaseUrl.
        if (string.IsNullOrWhiteSpace(Subdomain) || !Regex.IsMatch(Subdomain, "^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.IgnoreCase))
        {
            throw new InvalidOperationException($"{SectionName}:Subdomain is not configured or is invalid (set {SectionName}:BaseUrl to override).");
        }

        return $"https://{Subdomain.ToLowerInvariant()}.chargify.com/";
    }

    public static bool IsSafeHandle(string handle) =>
        Regex.IsMatch(handle, "^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$");
}
