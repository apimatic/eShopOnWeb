using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings of the Maxio Advanced Billing integration, bound from the <c>Maxio</c>
/// configuration section. None of them has a site-specific default: the same build runs
/// against whichever Maxio site and catalog the deployment configures.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Environment used when <see cref="Environment"/> is not configured (the spec's <c>default-environment</c>).</summary>
    public const string DefaultEnvironment = "US";

    // Server URL templates per hosting environment, from `x-server-configuration` in the
    // Maxio OpenAPI document (`production` server of each environment).
    private static readonly IReadOnlyDictionary<string, string> _serverTemplates =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["US"] = "https://{site}.chargify.com",
            ["EU"] = "https://{site}.ebilling.maxio.com"
        };

    // `Collection-Method` enum of the Maxio OpenAPI document.
    internal static readonly IReadOnlySet<string> CollectionMethods =
        new HashSet<string>(StringComparer.Ordinal) { "automatic", "remittance", "prepaid", "invoice" };

    /// <summary>API key of the Maxio site (secret). Sent as the HTTP Basic user name.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the Maxio site - the <c>{site}</c> variable of the server URL.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override. When set it is used verbatim as the API base address and
    /// <see cref="Subdomain"/> / <see cref="Environment"/> are not consulted.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Maxio hosting environment of the site: <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary>Optional handle of the plan used when a subscribe request does not name one.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// How Maxio collects payment for subscriptions opened here. This API does not capture
    /// payment details, so the default is <c>remittance</c> (the shopper is invoiced); with
    /// <c>automatic</c> Maxio refuses signups that have no payment method on file.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Time allowed for a single HTTP attempt against Maxio.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Additional attempts for requests that are safe to repeat.</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>How long the plan catalog is cached in memory; 0 disables the cache.</summary>
    public int PlanCacheSeconds { get; set; } = 60;

    internal static IEnumerable<string> KnownEnvironments => _serverTemplates.Keys;

    internal string EffectiveEnvironment => string.IsNullOrWhiteSpace(Environment) ? DefaultEnvironment : Environment.Trim();

    internal bool HasBaseUrlOverride => !string.IsNullOrWhiteSpace(BaseUrl);

    internal static bool IsKnownEnvironment(string environment) => _serverTemplates.ContainsKey(environment);

    /// <summary>
    /// The address every Maxio request path is appended to: <see cref="BaseUrl"/> as
    /// configured, otherwise the environment's server URL for <see cref="Subdomain"/>.
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (HasBaseUrlOverride)
        {
            return BaseUrl!;
        }

        if (!_serverTemplates.TryGetValue(EffectiveEnvironment, out var template))
        {
            throw new InvalidOperationException($"Unknown Maxio environment '{EffectiveEnvironment}'.");
        }

        return template.Replace("{site}", Subdomain, StringComparison.Ordinal);
    }
}
