using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the
/// <c>Maxio:</c> configuration section. Values are never stored in the repository;
/// they come from user secrets, environment variables, or the host configuration.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options class binds to.</summary>
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio API key (<c>Maxio:ApiKey</c>, environment fallback <c>MAXIO_API_KEY</c>).
    /// Used as the username of the HTTP Basic auth scheme defined by the Maxio OpenAPI
    /// specification (the password is the literal <c>x</c>).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (<c>Maxio:Subdomain</c>, environment fallback
    /// <c>MAXIO_SITE_SUBDOMAIN</c>). The API base URL is derived from it using the
    /// server template from the Maxio OpenAPI specification:
    /// <c>https://{site}.chargify.com</c>.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the Maxio product family that contains the subscribable plans
    /// (<c>Maxio:ProductFamilyHandle</c>, environment fallback
    /// <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c>).
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address override (<c>Maxio:BaseUrl</c>). When set, it is used
    /// verbatim as the API base address instead of deriving one from
    /// <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Fills any value that was not provided through configuration from the
    /// corresponding environment variable. Secret values themselves are never
    /// persisted anywhere.
    /// </summary>
    public void ApplyEnvironmentVariableFallbacks()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            ApiKey = Environment.GetEnvironmentVariable("MAXIO_API_KEY");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            Subdomain = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            ProductFamilyHandle = Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY");
        }
    }

    /// <summary>
    /// Resolves the Maxio API base address: <see cref="BaseUrl"/> verbatim when set,
    /// otherwise derived from <see cref="Subdomain"/> using the server template from
    /// the Maxio OpenAPI specification.
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var baseUrl = BaseUrl!.Trim();
            return baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            // Server template from the Maxio OpenAPI specification: https://{site}.chargify.com
            return $"https://{Subdomain!.Trim()}.chargify.com/";
        }

        throw new InvalidOperationException(
            "The Maxio integration is not configured. Set either 'Maxio:BaseUrl' or " +
            "'Maxio:Subdomain' (environment fallback: MAXIO_SITE_SUBDOMAIN).");
    }

    /// <summary>
    /// Validates that the options contain everything needed to call the Maxio API.
    /// </summary>
    public void Validate()
    {
        ResolveBaseUrl();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "The Maxio integration is not configured. Set 'Maxio:ApiKey' " +
                "(environment fallback: MAXIO_API_KEY).");
        }
    }
}