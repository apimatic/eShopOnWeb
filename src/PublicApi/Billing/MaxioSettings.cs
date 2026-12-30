using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio:</c> configuration section.
/// Values come from user-secrets / environment / host configuration — never from a file in the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (sent as the Basic-auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; the API base address is derived from it.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address instead of the
    /// address derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// <c>Maxio:Environment</c> — optional hosting region of the site: <c>US</c> (default) or <c>EU</c>.
    /// Ignored when <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>Per-attempt timeout for one HTTP attempt to Maxio.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>SDK retries for retryable failures (idempotent verbs, or 408/425/429/503 on any verb).</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>Total time one API request may spend talking to Maxio, across every call and retry it makes.</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>How long the plan catalog is cached in memory.</summary>
    public TimeSpan PlanCacheDuration { get; set; } = TimeSpan.FromSeconds(60);

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Startup validation for <see cref="MaxioSettings"/>; registered with <c>ValidateOnStart</c> so the host refuses
/// to boot when a required setting is missing. Messages name the configuration key, never the value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, an environment variable (Maxio__ApiKey) or your secret store.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
            }
            else if (Uri.CheckHostName(options.Subdomain.Trim()) == UriHostNameType.Unknown || options.Subdomain.Contains('.'))
            {
                failures.Add("Maxio:Subdomain must be a bare site subdomain (no scheme, dots or path).");
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var baseUri)
                 || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        }

        if (!string.IsNullOrWhiteSpace(options.Environment)
            && !string.Equals(options.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !options.IsEu)
        {
            failures.Add("Maxio:Environment must be 'US' or 'EU'.");
        }

        if (options.AttemptTimeout <= TimeSpan.Zero) failures.Add("Maxio:AttemptTimeout must be positive.");
        if (options.CallBudget <= TimeSpan.Zero) failures.Add("Maxio:CallBudget must be positive.");
        if (options.MaxRetries < 0) failures.Add("Maxio:MaxRetries must not be negative.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
