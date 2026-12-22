using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section (see <see cref="SectionName"/>).
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio API key. Per the Maxio OpenAPI specification it is sent as the username of an
    /// HTTP Basic credential, with "x" as the password.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The Maxio site subdomain — the {site} placeholder of the API server template
    /// https://{site}.chargify.com (US) or https://{site}.ebilling.maxio.com (EU).
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscription plans offered by this app.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override. When set, it is used verbatim as the API base address instead of
    /// deriving one from <see cref="Subdomain"/> and <see cref="Environment"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio hosting environment ("US" or "EU"), per the x-server-configuration of the
    /// OpenAPI specification. Only used when deriving the base URL from the subdomain.
    /// Defaults to "US" when not set.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// The payment collection method used when creating subscriptions (spec:
    /// components/schemas/Collection-Method.yaml — "automatic", "remittance" or "prepaid").
    /// Defaults to "remittance": the subscribe flow collects no payment method, so
    /// subscriptions are invoiced rather than auto-charged. Set this to another value for
    /// sites where subscriptions are expected to carry a payment profile collected elsewhere
    /// (e.g. via Maxio.js).
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when set, otherwise
    /// https://{Subdomain}.chargify.com (US) or https://{Subdomain}.ebilling.maxio.com (EU).
    /// Returns false when the options do not describe a usable address.
    /// </summary>
    public bool TryResolveBaseUrl(out Uri? baseUrl)
    {
        baseUrl = null;

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var parsed) &&
                (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
            {
                // Ensure a trailing "/" so relative request paths resolve beneath the base.
                baseUrl = parsed.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
                    ? parsed
                    : new Uri(parsed.AbsoluteUri + "/");
                return true;
            }

            return false;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            return false;
        }

        var environment = string.IsNullOrWhiteSpace(Environment) ? "US" : Environment.Trim();
        var host = environment.ToUpperInvariant() switch
        {
            "US" => $"{Subdomain.Trim()}.chargify.com",
            "EU" => $"{Subdomain.Trim()}.ebilling.maxio.com",
            _ => null
        };

        if (host is null)
        {
            return false;
        }

        baseUrl = new Uri($"https://{host}/");
        return true;
    }
}