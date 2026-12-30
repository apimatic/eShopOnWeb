using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value is hard-coded: the same build
/// runs against any Maxio site and catalog. Secrets come from user-secrets (Development) or the
/// deployment's secret store / environment — never from a file in the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (Basic-auth user name). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain the base URL is derived from. Required.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are the offered plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional override. When set it is used verbatim as the API base address
    /// instead of the address derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional Maxio region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary>Per-attempt HTTP timeout for one Maxio request.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>SDK retries for retryable failures (GET/DELETE on 5xx and transport faults; any verb on 408/425/429/503).</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>Total budget for all Maxio calls made while serving one API request.</summary>
    public int RequestBudgetSeconds { get; set; } = 30;

    /// <summary>Budget for the re-read that settles a write whose outcome is unknown (runs after the request budget).</summary>
    public int SettleBudgetSeconds { get; set; } = 15;

    /// <summary>How long a complete plan catalog read is cached.</summary>
    public int PlanCacheSeconds { get; set; } = 60;

    public bool IsEuEnvironment =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Refuses to start the host when a required Maxio setting is missing or blank, naming the key and never
/// echoing a value. Registered with <c>ValidateOnStart()</c>, so the failure happens at boot, not on the
/// first shopper request.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings s)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(s.ApiKey))
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, the Maxio__ApiKey/MAXIO_API_KEY environment variable, or your secret store.");
        if (string.IsNullOrWhiteSpace(s.Subdomain) && string.IsNullOrWhiteSpace(s.BaseUrl))
            failures.Add("Maxio:Subdomain is not configured (and no Maxio:BaseUrl override is set).");
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl)
            && !(Uri.TryCreate(s.BaseUrl.Trim(), UriKind.Absolute, out var uri)
                 && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        if (!string.IsNullOrWhiteSpace(s.Environment)
            && !string.Equals(s.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(s.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be 'US' or 'EU' when set.");
        if (s.AttemptTimeoutSeconds <= 0 || s.RequestBudgetSeconds <= 0 || s.SettleBudgetSeconds <= 0)
            failures.Add("Maxio timeout settings must be positive.");
        if (s.MaxRetries < 0 || s.PlanCacheSeconds < 0)
            failures.Add("Maxio:MaxRetries and Maxio:PlanCacheSeconds must not be negative.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
