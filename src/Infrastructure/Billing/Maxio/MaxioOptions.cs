using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section.
/// <para>
/// The four bound keys are <c>Maxio:ApiKey</c>, <c>Maxio:Subdomain</c>,
/// <c>Maxio:ProductFamilyHandle</c> and <c>Maxio:BaseUrl</c>. No value is hard-coded here.
/// <c>Environment</c> is populated from MAXIO_ENVIRONMENT (never from appsettings) and selects
/// one of the server URL templates published by the Maxio OpenAPI specification.
/// </para>
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim base URL override.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Maxio hosting environment (US or EU), from MAXIO_ENVIRONMENT.</summary>
    public string Environment { get; set; } = "US";

    /// <summary>
    /// Resolves the API base address from the spec's server templates, unless an explicit
    /// override was supplied. A trailing slash is trimmed only so relative paths can be
    /// appended; no other part of an override is modified.
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http or https URL.");
            }

            return BaseUrl.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured and Maxio:BaseUrl was not supplied.");
        }

        // Server templates from maxio-spec/maxio/openapi.yaml (x-server-configuration).
        return Environment?.Trim().ToUpperInvariant() switch
        {
            "US" => $"https://{Subdomain}.chargify.com",
            "EU" => $"https://{Subdomain}.ebilling.maxio.com",
            _ => throw new InvalidOperationException(
                "MAXIO_ENVIRONMENT must be US or EU (see the Maxio OpenAPI server templates).")
        };
    }
}
