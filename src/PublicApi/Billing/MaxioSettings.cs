using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Values come from user-secrets in
/// development and from environment variables in deployments — never from a file in the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (sent as the Basic-auth user name).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the site subdomain, used to derive the API host.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for one HTTP attempt to Maxio.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// SDK retries for idempotent reads (GET). Writes are always sent once, whatever this says.
    /// </summary>
    public int ReadMaxRetries { get; set; } = 3;

    /// <summary>Total budget for all Maxio work done while serving one inbound request.</summary>
    public int RequestBudgetSeconds { get; set; } = 45;

    /// <summary>Budget for the read that settles a write whose outcome is unknown.</summary>
    public int ReconcileTimeoutSeconds { get; set; } = 20;

    /// <summary>How long the plan catalog is cached.</summary>
    public int PlanCacheSeconds { get; set; } = 60;

    /// <summary>A claim still "in flight" after this long is treated as abandoned and settled against Maxio.</summary>
    public int ClaimLeaseSeconds { get; set; } = 120;

    public TimeSpan AttemptTimeout => TimeSpan.FromSeconds(AttemptTimeoutSeconds);
    public TimeSpan RequestBudget => TimeSpan.FromSeconds(RequestBudgetSeconds);
    public TimeSpan ReconcileTimeout => TimeSpan.FromSeconds(ReconcileTimeoutSeconds);
    public TimeSpan PlanCacheDuration => TimeSpan.FromSeconds(PlanCacheSeconds);
    public TimeSpan ClaimLease => TimeSpan.FromSeconds(ClaimLeaseSeconds);
}

/// <summary>
/// Startup validation (run by <c>ValidateOnStart</c>): the host refuses to start with a missing or blank
/// credential instead of failing on the first billing call. Messages name the key, never the value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it with 'dotnet user-secrets' (development) or the MAXIO_API_KEY environment variable.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured. Set it with 'dotnet user-secrets' (development) or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                failures.Add("Maxio:Subdomain is not configured (and no Maxio:BaseUrl override is set). Set it with 'dotnet user-secrets' (development) or the MAXIO_SITE_SUBDOMAIN environment variable.");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUri)
                 || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add("Maxio:BaseUrl is set but is not an absolute http(s) URL.");
        }

        if (settings.AttemptTimeoutSeconds <= 0) failures.Add("Maxio:AttemptTimeoutSeconds must be positive.");
        if (settings.ReadMaxRetries < 0) failures.Add("Maxio:ReadMaxRetries must not be negative.");
        if (settings.RequestBudgetSeconds <= 0) failures.Add("Maxio:RequestBudgetSeconds must be positive.");
        if (settings.ReconcileTimeoutSeconds <= 0) failures.Add("Maxio:ReconcileTimeoutSeconds must be positive.");
        if (settings.PlanCacheSeconds < 0) failures.Add("Maxio:PlanCacheSeconds must not be negative.");
        if (settings.ClaimLeaseSeconds <= settings.RequestBudgetSeconds) failures.Add("Maxio:ClaimLeaseSeconds must exceed Maxio:RequestBudgetSeconds.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
