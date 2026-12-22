using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section (user-secrets / environment / appsettings).
///
/// Keys:
///   Maxio:ApiKey              - Maxio API key (username for HTTP Basic auth; password is always "x" per the OpenAPI spec).
///   Maxio:Subdomain           - Advanced Billing site subdomain, used to derive the base URL.
///   Maxio:ProductFamilyHandle - Handle of the Product Family that contains the subscribable plans.
///   Maxio:BaseUrl             - Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address.
    /// Per the OpenAPI spec (maxio-spec/maxio/openapi.yaml, x-server-configuration), the default
    /// production server template is "https://{site}.chargify.com" (US environment, the spec default).
    /// An explicitly configured BaseUrl always wins.
    /// </summary>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException(
                    $"Maxio:BaseUrl '{BaseUrl}' is not a valid absolute http(s) URL.");
            }

            // Ensure a trailing slash so relative request URIs resolve against the base path.
            if (!uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
            {
                uri = new Uri(uri.ToString().TrimEnd('/') + "/");
            }

            return uri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio integration is not configured: set either Maxio:BaseUrl or Maxio:Subdomain.");
        }

        return new Uri($"https://{Subdomain.TrimEnd('.')}.chargify.com/");
    }
}