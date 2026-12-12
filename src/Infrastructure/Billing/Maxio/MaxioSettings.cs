using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the <c>Maxio</c> configuration section. No value has a default: every deployment
/// supplies its own site, key and catalog (user-secrets in development, environment/secret store
/// elsewhere).
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Advanced Billing API key (HTTP Basic username).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the site subdomain; used to build the base URL.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim instead of the subdomain-derived URL.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for one HTTP request to Maxio.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Total budget for a read endpoint (all its Maxio calls and retries).</summary>
    public TimeSpan ReadBudget { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Total budget for the subscribe flow (catalog, customer, subscription, re-finds).</summary>
    public TimeSpan WriteBudget { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Returns one message per problem, naming the configuration key and never its value.
    /// An empty list means the settings are usable.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            problems.Add("Maxio:ApiKey is not configured.");
        }
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            problems.Add("Maxio:ProductFamilyHandle is not configured.");
        }
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
            {
                problems.Add("Maxio:Subdomain is not configured (and no Maxio:BaseUrl override is set).");
            }
        }
        else if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            problems.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        }
        if (AttemptTimeout <= TimeSpan.Zero || ReadBudget <= TimeSpan.Zero || WriteBudget <= TimeSpan.Zero)
        {
            problems.Add("Maxio timeouts must be positive.");
        }
        return problems;
    }
}
