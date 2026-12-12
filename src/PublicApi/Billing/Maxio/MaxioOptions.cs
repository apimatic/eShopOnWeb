using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Values come from the environment, user-secrets
/// or a secret store — never from a file in the repository.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (sent as the Basic-auth user name). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the site subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose plans this app offers. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address instead of the
    /// address derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Upper bound for one HTTP attempt to Maxio (the SDK retries idempotent reads).</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Total budget for all Maxio work done while serving one inbound API request.</summary>
    public TimeSpan RequestBudget { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Budget for the re-read that settles a write whose outcome is unknown. Runs on its own token so it
    /// still happens when the request budget is what interrupted the write.
    /// </summary>
    public TimeSpan ReconciliationBudget { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a complete plan catalog is cached.</summary>
    public TimeSpan PlanCacheDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Products requested per page when listing plans (Maxio allows at most 200).</summary>
    public int PlanPageSize { get; set; } = 200;

    /// <summary>Hard cap on plan pages read; reaching it marks the catalog as partial.</summary>
    public int MaxPlanPages { get; set; } = 5;
}

/// <summary>
/// Startup validation: the host refuses to start when a required Maxio setting is missing or blank. Messages
/// name the configuration key and never echo a value.
/// </summary>
public sealed class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it via environment variable, user-secrets or your secret store.");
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
                failures.Add("Maxio:Subdomain must be a bare site subdomain, not a host name or URL.");
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri)
                 || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        }

        if (options.AttemptTimeout <= TimeSpan.Zero || options.RequestBudget <= TimeSpan.Zero
            || options.ReconciliationBudget <= TimeSpan.Zero)
        {
            failures.Add("Maxio timeouts must be positive.");
        }

        if (options.PlanPageSize is < 1 or > 200)
        {
            failures.Add("Maxio:PlanPageSize must be between 1 and 200.");
        }

        if (options.MaxPlanPages < 1)
        {
            failures.Add("Maxio:MaxPlanPages must be at least 1.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
