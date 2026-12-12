using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Secrets are supplied by the host's configuration
/// providers (user-secrets in development, environment variables / a secret store when deployed) — never by a
/// checked-in file.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (sent as the Basic-auth user name). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the site subdomain; selects which Maxio site (sandbox or live) is used. Required.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set, used verbatim as the API base address instead of the address
    /// derived from the subdomain.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional hosting region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary>Per-attempt HTTP timeout for one request to Maxio.</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;

    /// <summary>Total budget for one Maxio read, retries and backoff included.</summary>
    public int ReadBudgetSeconds { get; set; } = 30;

    /// <summary>Total budget for one Maxio write (writes are sent once; never resent by the SDK).</summary>
    public int WriteBudgetSeconds { get; set; } = 20;

    /// <summary>How long a complete (non-truncated) plan catalog is cached.</summary>
    public int CatalogCacheSeconds { get; set; } = 60;

    /// <summary>Page cap for the catalog read (200 products per page).</summary>
    public int CatalogMaxPages { get; set; } = 5;

    /// <summary>
    /// How long a pending claim is honoured before it is considered abandoned and settled by reading back from Maxio.
    /// Must exceed <see cref="WriteBudgetSeconds"/>.
    /// </summary>
    public int PendingClaimTimeoutSeconds { get; set; } = 120;

    internal bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    /// <summary>The family id as the product-family endpoints take it: <c>handle:{handle}</c>.</summary>
    internal string ProductFamilyIdForApi
    {
        get
        {
            var handle = ProductFamilyHandle!.Trim();
            return handle.StartsWith("handle:", StringComparison.Ordinal) ? handle : "handle:" + handle;
        }
    }
}

/// <summary>
/// Startup validation (registered with <c>ValidateOnStart</c>): the host refuses to start when a required Maxio
/// setting is missing or blank. Messages name the configuration key only — never a value.
/// </summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        void Require(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                failures.Add($"{key} is not configured. Set it via user-secrets, an environment variable or your secret store.");
            }
        }

        Require(options.ApiKey, "Maxio:ApiKey");
        Require(options.Subdomain, "Maxio:Subdomain");
        Require(options.ProductFamilyHandle, "Maxio:ProductFamilyHandle");

        if (!string.IsNullOrWhiteSpace(options.BaseUrl) &&
            !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
        {
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when it is set.");
        }

        if (!string.IsNullOrWhiteSpace(options.Environment) &&
            !string.Equals(options.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(options.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
        {
            failures.Add("Maxio:Environment must be US or EU when it is set.");
        }

        if (options.RequestTimeoutSeconds <= 0 || options.ReadBudgetSeconds <= 0 || options.WriteBudgetSeconds <= 0 ||
            options.CatalogMaxPages <= 0 || options.CatalogCacheSeconds < 0)
        {
            failures.Add("Maxio timeouts, budgets and the catalog page cap must be positive.");
        }

        if (options.PendingClaimTimeoutSeconds <= options.WriteBudgetSeconds)
        {
            failures.Add("Maxio:PendingClaimTimeoutSeconds must exceed Maxio:WriteBudgetSeconds.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
