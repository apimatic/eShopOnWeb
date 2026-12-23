using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings of the Maxio Advanced Billing integration, bound from the <c>Maxio</c> configuration
/// section. None of these have a usable default: every deployment supplies its own site,
/// credentials and catalog (user-secrets in development, environment variables / a secret store
/// elsewhere - e.g. <c>Maxio__ApiKey</c>).
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    // Values Maxio accepts for a subscription's payment_collection_method.
    private static readonly string[] _collectionMethods = { "automatic", "remittance", "prepaid", "invoice" };

    /// <summary>API key of the Maxio site. Sent as the HTTP Basic user name. Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the Maxio site, used to derive the API address when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override of the API base address. When set it is used verbatim and
    /// <see cref="Subdomain"/> / <see cref="Environment"/> are ignored.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio hosting environment of the site: <c>US</c> (default) or <c>EU</c>. Only used to derive
    /// the API address from <see cref="Subdomain"/>.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// How Maxio collects payment for subscriptions created by the store. Defaults to
    /// <c>remittance</c>: an invoice is issued at signup and at each renewal and nothing is charged
    /// automatically - the only method that works without a payment method on file, and this API
    /// never captures one. Sites on Maxio's legacy Statements architecture use <c>invoice</c>
    /// instead. Set to an empty value to send nothing and let the site default apply.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-request timeout. Maxio itself cuts requests off after 120 seconds.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Maximum number of requests in flight to Maxio from this process. Maxio limits a site by
    /// concurrency (4 simultaneous requests), not by rate.
    /// </summary>
    public int MaxConcurrentRequests { get; set; } = 4;

    /// <summary>How many times a failed read (GET) is retried. Writes are never retried blindly.</summary>
    public int MaxReadRetries { get; set; } = 2;

    /// <summary>How long the plan catalog is cached in memory. 0 disables caching.</summary>
    public int PlanCacheSeconds { get; set; } = 30;

    /// <summary>
    /// Returns the problems that prevent the integration from talking to Maxio; empty when usable.
    /// Messages name settings, never their values.
    /// </summary>
    public IReadOnlyList<string> GetConfigurationProblems()
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            problems.Add($"{SectionName}:{nameof(ApiKey)} is not set.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            problems.Add($"{SectionName}:{nameof(ProductFamilyHandle)} is not set.");
        }

        if (!string.IsNullOrWhiteSpace(PaymentCollectionMethod) &&
            !_collectionMethods.Contains(PaymentCollectionMethod.Trim()))
        {
            problems.Add($"{SectionName}:{nameof(PaymentCollectionMethod)} must be one of: {string.Join(", ", _collectionMethods)}.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                problems.Add($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(Subdomain))
        {
            problems.Add($"{SectionName}:{nameof(Subdomain)} is not set (and {SectionName}:{nameof(BaseUrl)} is not set either).");
        }
        else
        {
            if (!IsValidSubdomain(Subdomain.Trim()))
            {
                problems.Add($"{SectionName}:{nameof(Subdomain)} may only contain letters, digits and hyphens.");
            }

            if (ResolveHostSuffix() is null)
            {
                problems.Add($"{SectionName}:{nameof(Environment)} must be 'US' or 'EU'.");
            }
        }

        return problems;
    }

    /// <summary>
    /// The address every request path is appended to, without a trailing slash.
    /// <see cref="BaseUrl"/> wins when present; otherwise the address is derived from the
    /// subdomain and hosting environment.
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.Trim().TrimEnd('/');
        }

        var suffix = ResolveHostSuffix()
            ?? throw new InvalidOperationException($"{SectionName}:{nameof(Environment)} must be 'US' or 'EU'.");
        return $"https://{Subdomain!.Trim()}.{suffix}";
    }

    private string? ResolveHostSuffix()
    {
        var environment = string.IsNullOrWhiteSpace(Environment) ? "US" : Environment.Trim();
        if (environment.Equals("US", StringComparison.OrdinalIgnoreCase))
        {
            return "chargify.com";
        }

        if (environment.Equals("EU", StringComparison.OrdinalIgnoreCase))
        {
            return "ebilling.maxio.com";
        }

        return null;
    }

    private static bool IsValidSubdomain(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
