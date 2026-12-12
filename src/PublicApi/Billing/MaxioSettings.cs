using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio:</c> configuration section.
/// Values come from user-secrets (development) or the environment / a secret store
/// (<c>Maxio__ApiKey</c>, ...). Nothing here has a default: a missing value stops the host from starting.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site's API key (HTTP Basic username; the password is the constant "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; the API host is derived from it.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional. When set, used verbatim as the API base address instead of the subdomain-derived host.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total time one read endpoint may spend on Maxio calls (all attempts, all pages).</summary>
    public TimeSpan ReadBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Total time the subscribe flow may spend on Maxio calls. Runs independently of the shopper's connection.</summary>
    public TimeSpan WriteBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Per-attempt HTTP timeout for a single Maxio request.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Upper bound on product pages walked when listing plans (200 products per page).</summary>
    public int MaxPlanPages { get; set; } = 10;

    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>Start-time validation for <see cref="MaxioSettings"/>. Messages name the key, never the value.</summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, the Maxio__ApiKey environment variable, or your secret store.");

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured.");

        if (settings.HasBaseUrl)
        {
            if (!Uri.TryCreate(settings.BaseUrl!.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when it is set.");
            }
        }
        else if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        }

        if (settings.ReadBudget <= TimeSpan.Zero || settings.WriteBudget <= TimeSpan.Zero || settings.AttemptTimeout <= TimeSpan.Zero)
            failures.Add("Maxio budgets and timeouts must be positive.");

        if (settings.MaxPlanPages < 1)
            failures.Add("Maxio:MaxPlanPages must be at least 1.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
