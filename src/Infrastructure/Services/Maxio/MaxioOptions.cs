using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section (see appsettings.json). Values are expected to come from
/// user-secrets (Development) or environment variables such as Maxio__ApiKey —
/// never hard-coded.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio Advanced Billing API key (Basic Auth username; password is the literal "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain, e.g. "my-site" for https://my-site.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family that contains the subscription plans (e.g. "eshop-subscribe").</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim instead of a
    /// URL derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional Maxio hosting environment ("US" or "EU"), used only when <see cref="BaseUrl"/>
    /// is not set. Falls back to the MAXIO_ENVIRONMENT environment variable, then "US".
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Payment collection method used when signing customers up (default "invoice").
    /// "invoice" is valid on legacy Statements-Architecture sites and is normalized to
    /// "remittance" on Relationship Invoicing sites, which makes it the most portable
    /// choice for sites that do not require a card on file. Override per site if needed.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "invoice";

    public const string DefaultPaymentCollectionMethod = "invoice";

    /// <summary>Resolves the API base address: BaseUrl override, or derived from Subdomain + environment.</summary>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUrl) ||
                (baseUrl.Scheme != Uri.UriSchemeHttp && baseUrl.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException(
                    $"{SectionName}:BaseUrl must be an absolute http(s) URL when set. Got: '{BaseUrl}'.");
            }

            return baseUrl;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"{SectionName}:BaseUrl or {SectionName}:Subdomain must be configured for the Maxio integration.");
        }

        var environment = ResolveEnvironment();
        var host = environment.Equals("EU", StringComparison.OrdinalIgnoreCase)
            ? $"{Subdomain}.ebilling.maxio.com"
            : $"{Subdomain}.chargify.com";

        return new Uri($"https://{host}");
    }

    private string ResolveEnvironment()
    {
        if (!string.IsNullOrWhiteSpace(Environment))
        {
            return Environment!;
        }

        var fromEnv = System.Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        return string.IsNullOrWhiteSpace(fromEnv) ? "US" : fromEnv!;
    }
}