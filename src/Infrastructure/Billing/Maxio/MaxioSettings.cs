using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value is hard-coded: the same build runs
/// against any Maxio site and catalog.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site's API key (secret; user-secrets / environment only).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; used to derive the API base address.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are the plans on offer.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address instead of the
    /// address derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// <c>Maxio:Environment</c> — optional hosting region, <c>US</c> (default) or <c>EU</c>; selects the
    /// derived base address when <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>Per-attempt timeout for one HTTP request to Maxio.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Total budget for all Maxio calls made while serving one API request.</summary>
    public TimeSpan OperationBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>How long the plan catalog is cached.</summary>
    public TimeSpan PlanCacheDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Maximum concurrent requests this process sends to Maxio.</summary>
    public int MaxConcurrentRequests { get; set; } = 4;
}

/// <summary>Refuses to start the host when a required Maxio setting is missing or malformed.</summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        // Messages name the configuration key only — never the value, present or absent.
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets or the environment (MAXIO_API_KEY or Maxio__ApiKey).");

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured (MAXIO_DEFAULT_PRODUCT_FAMILY or Maxio__ProductFamilyHandle).");

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain))
                failures.Add("Maxio:Subdomain is not configured and no Maxio:BaseUrl override is set (MAXIO_SITE_SUBDOMAIN or Maxio__Subdomain).");
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        }

        if (!string.IsNullOrWhiteSpace(settings.Environment) && MaxioEnvironment.TryParse(settings.Environment) is null)
            failures.Add("Maxio:Environment must be 'US' or 'EU' when set.");

        if (settings.RequestTimeout <= TimeSpan.Zero) failures.Add("Maxio:RequestTimeout must be positive.");
        if (settings.OperationBudget <= TimeSpan.Zero) failures.Add("Maxio:OperationBudget must be positive.");
        if (settings.MaxConcurrentRequests < 1) failures.Add("Maxio:MaxConcurrentRequests must be at least 1.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
