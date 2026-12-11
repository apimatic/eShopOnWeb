using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Secrets (the API key) come from
/// user-secrets / environment / a secret store — never from appsettings files in the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (Basic-auth username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain the base URL is derived from. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are offered as plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for one HTTP attempt to Maxio.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for one read call (all SDK attempts + backoff).</summary>
    public int ReadBudgetSeconds { get; set; } = 15;

    /// <summary>Total budget for one write call. Writes are not tied to the caller's connection.</summary>
    public int WriteBudgetSeconds { get; set; } = 25;

    /// <summary>Hard cap on product-listing pages (200 products per page) walked for the plan catalog.</summary>
    public int MaxPlanPages { get; set; } = 5;
}

/// <summary>
/// Fails host start-up (via <c>ValidateOnStart</c>) when a required Maxio setting is missing or blank.
/// Messages name the configuration key, never its value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    private static readonly Regex SubdomainPattern = new("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$", RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, the MAXIO_API_KEY environment variable, or your secret store.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured (environment variable MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri)
                || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when it is set.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured (environment variable MAXIO_SITE_SUBDOMAIN), and no Maxio:BaseUrl override is set.");
        }

        if (!string.IsNullOrWhiteSpace(options.Subdomain) && !SubdomainPattern.IsMatch(options.Subdomain.Trim()))
        {
            failures.Add("Maxio:Subdomain must be a bare DNS label (letters, digits, hyphens), not a URL.");
        }

        if (options.AttemptTimeoutSeconds <= 0 || options.ReadBudgetSeconds <= 0 || options.WriteBudgetSeconds <= 0)
        {
            failures.Add("Maxio timeout/budget settings must be positive.");
        }

        if (options.MaxPlanPages <= 0)
        {
            failures.Add("Maxio:MaxPlanPages must be positive.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
