using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration, bound from the <c>Maxio</c> configuration section.
/// None of these have site-specific defaults: supply them through user-secrets, environment variables
/// (e.g. <c>Maxio__ApiKey</c>) or a secret store - never through a file in source control.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>The Maxio environment name for sites hosted in the US (<c>https://{subdomain}.chargify.com</c>).</summary>
    public const string UsEnvironment = "US";

    /// <summary>The Maxio environment name for sites hosted in the EU (<c>https://{subdomain}.ebilling.maxio.com</c>).</summary>
    public const string EuEnvironment = "EU";

    private static readonly Regex _subdomainPattern = new("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>API key of the Maxio site. Sent as the HTTP Basic user name. Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the Maxio site. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>API handle of the product family whose products are offered as subscription plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override. When set it is used verbatim as the API base address and nothing is derived from
    /// <see cref="Subdomain"/> or <see cref="Environment"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Maxio hosting environment of the site: <c>US</c> (default) or <c>EU</c>. Ignored when <see cref="BaseUrl"/> is set.</summary>
    public string? Environment { get; set; }

    /// <summary>Optional plan handle to subscribe to when a subscribe request does not name a plan.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// How Maxio collects payment for subscriptions created here. This integration captures no payment
    /// profile, so the default is <c>remittance</c> (invoice the customer) - <c>automatic</c> would require a
    /// card on file. Leave empty to use the site's default collection method.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-call timeout. Maxio itself cuts requests off after 120 seconds.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Maximum concurrent calls from this process. Maxio processes at most 4 concurrent calls per site.</summary>
    public int MaxConcurrentRequests { get; set; } = 4;

    /// <summary>How long the plan catalog is cached in memory. 0 disables caching.</summary>
    public int PlanCacheSeconds { get; set; } = 60;

    /// <summary>How long to stop calling Maxio after it answers 429, when it does not say how long to wait.</summary>
    public int RateLimitCooldownSeconds { get; set; } = 60;

    /// <summary>Names the settings that are missing or invalid. Empty when the integration is usable.</summary>
    public IReadOnlyList<string> GetConfigurationProblems()
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            problems.Add($"{SectionName}:{nameof(ApiKey)} is not set");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            problems.Add($"{SectionName}:{nameof(ProductFamilyHandle)} is not set");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                problems.Add($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL");
            }
        }
        else if (string.IsNullOrWhiteSpace(Subdomain))
        {
            problems.Add($"{SectionName}:{nameof(Subdomain)} is not set");
        }
        else if (!_subdomainPattern.IsMatch(Subdomain.Trim()))
        {
            problems.Add($"{SectionName}:{nameof(Subdomain)} is not a valid site subdomain");
        }
        else if (!IsEnvironment(UsEnvironment) && !IsEnvironment(EuEnvironment))
        {
            problems.Add($"{SectionName}:{nameof(Environment)} must be '{UsEnvironment}' or '{EuEnvironment}'");
        }

        return problems;
    }

    /// <summary>
    /// The API base address, without a trailing slash: <see cref="BaseUrl"/> verbatim when set, otherwise
    /// derived from <see cref="Subdomain"/> and <see cref="Environment"/>. Call only when
    /// <see cref="GetConfigurationProblems"/> reports nothing.
    /// </summary>
    public string GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.Trim().TrimEnd('/');
        }

        var subdomain = Subdomain!.Trim().ToLowerInvariant();
        return IsEnvironment(EuEnvironment)
            ? $"https://{subdomain}.ebilling.maxio.com"
            : $"https://{subdomain}.chargify.com";
    }

    private bool IsEnvironment(string name) =>
        string.Equals(string.IsNullOrWhiteSpace(Environment) ? UsEnvironment : Environment.Trim(), name, StringComparison.OrdinalIgnoreCase);
}
