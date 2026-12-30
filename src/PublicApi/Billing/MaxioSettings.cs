using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio:</c> configuration section.
/// Values are never hard-coded: in development they come from .NET user-secrets, in a deployment from
/// the host's configuration (environment variables such as <c>Maxio__ApiKey</c>, a vault, ...).
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (sent as the Basic-auth user name, password "x"). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for one HTTP call to Maxio.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Total budget for all the Maxio calls one PublicApi request makes.</summary>
    public TimeSpan RequestBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Fresh budget for the read that settles a write whose outcome is unknown.</summary>
    public TimeSpan ReconciliationBudget { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// Startup validation for <see cref="MaxioSettings"/> (wired with <c>ValidateOnStart</c>): the host refuses to
/// start when a required value is missing or blank. Messages name the key, never the value.
/// </summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets or the host's secret store.");

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured.");

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
                failures.Add("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).");
        }
        else if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        }

        if (options.AttemptTimeout <= TimeSpan.Zero) failures.Add("Maxio:AttemptTimeout must be positive.");
        if (options.RequestBudget <= TimeSpan.Zero) failures.Add("Maxio:RequestBudget must be positive.");
        if (options.ReconciliationBudget <= TimeSpan.Zero) failures.Add("Maxio:ReconciliationBudget must be positive.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
