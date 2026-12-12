using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value is ever defaulted to a real site,
/// key or catalog: the same build runs against any Maxio site and product family.
/// </summary>
/// <remarks>
/// Secrets are supplied by the environment (user-secrets in development, environment variables such as
/// <c>Maxio__ApiKey</c> or a vault-backed configuration provider in deployed environments) — never by
/// appsettings files.
/// </remarks>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (HTTP Basic user name; the password is the literal "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; selects the site (e.g. a sandbox site).</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address instead of the
    /// address derived from <see cref="Subdomain"/> (proxies, mock servers, non-standard hosts).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional hosting region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// <c>Maxio:PaymentCollectionMethod</c> — how new subscriptions are collected. Defaults to <c>remittance</c>
    /// (the shopper is invoiced; no card on file is needed), because this storefront does not capture payment
    /// methods. Relationship Invoicing sites accept <c>remittance</c>, <c>automatic</c>, <c>prepaid</c>; legacy
    /// statement-based sites accept <c>invoice</c>, <c>automatic</c>. <c>automatic</c> requires a payment method
    /// on file for any balance due at signup.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary><c>Maxio:AttemptTimeoutSeconds</c> — per-HTTP-attempt timeout. The whole-request budget is set by the subscription flow.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 15;

    /// <summary><c>Maxio:MaxPlanPages</c> — cap on catalogue pages (200 products each) read for the plan list.</summary>
    public int MaxPlanPages { get; set; } = 5;

    public bool UsesEuEnvironment => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Refuses to start the host when the Maxio settings are missing or malformed, instead of failing the first
/// shopper's request with an authentication error. Messages name the configuration key, never its value.
/// </summary>
public class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    private static readonly Regex SubdomainPattern = new("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$", RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = Validate(options).ToList();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    public static IEnumerable<string> Validate(MaxioOptions options)
    {
        const string hint = "Set it with 'dotnet user-secrets' (development) or the environment/secret store (deployments).";

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            yield return $"Maxio:ApiKey is not configured. {hint}";
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            yield return $"Maxio:ProductFamilyHandle is not configured. {hint}";
        }

        var hasBaseUrl = !string.IsNullOrWhiteSpace(options.BaseUrl);
        if (hasBaseUrl)
        {
            if (!Uri.TryCreate(options.BaseUrl!.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                yield return "Maxio:BaseUrl must be an absolute http(s) URL when it is set.";
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            yield return $"Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set). {hint}";
        }
        else if (!SubdomainPattern.IsMatch(options.Subdomain.Trim()))
        {
            yield return "Maxio:Subdomain must be a bare site subdomain (letters, digits and hyphens), not a URL.";
        }

        if (!string.IsNullOrWhiteSpace(options.Environment)
            && !string.Equals(options.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(options.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Maxio:Environment must be 'US' or 'EU' when it is set.";
        }

        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(options.PaymentCollectionMethod?.Trim(), out _))
        {
            yield return "Maxio:PaymentCollectionMethod must be one of 'remittance', 'automatic', 'prepaid' or 'invoice'.";
        }

        if (options.AttemptTimeoutSeconds is < 1 or > 120)
        {
            yield return "Maxio:AttemptTimeoutSeconds must be between 1 and 120.";
        }

        if (options.MaxPlanPages is < 1 or > 50)
        {
            yield return "Maxio:MaxPlanPages must be between 1 and 50.";
        }
    }
}
