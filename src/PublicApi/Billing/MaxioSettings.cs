using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section.
/// Secrets (<see cref="ApiKey"/>) come from user-secrets in development and from the deployment's
/// configuration provider (e.g. the <c>Maxio__ApiKey</c> environment variable) elsewhere — never from appsettings.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (sent as the Basic-auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; selects the site when no base URL override is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose plans this app offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for a single HTTP attempt to Maxio.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Total budget for one API operation (all Maxio calls it makes, retries included).</summary>
    public TimeSpan OperationBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Fresh budget given to the re-read that settles a write whose outcome is unknown.</summary>
    public TimeSpan SettleBudget { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a complete plan catalog read is reused before Maxio is asked again.</summary>
    public TimeSpan CatalogCacheDuration { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Startup validation: the host refuses to boot when a required Maxio setting is missing.
/// Messages name the configuration key, never its value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets or the deployment's secret store.");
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
        }
        else if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri)
                 || !(baseUri.Scheme == Uri.UriSchemeHttps
                      || (baseUri.Scheme == Uri.UriSchemeHttp && baseUri.IsLoopback)))
        {
            // The API key travels in every request's Authorization header: plain http only for a local mock.
            failures.Add("Maxio:BaseUrl must be an absolute https URL (http is accepted only for a loopback host).");
        }

        if (options.AttemptTimeout <= TimeSpan.Zero) failures.Add("Maxio:AttemptTimeout must be positive.");
        if (options.OperationBudget <= TimeSpan.Zero) failures.Add("Maxio:OperationBudget must be positive.");
        if (options.SettleBudget <= TimeSpan.Zero) failures.Add("Maxio:SettleBudget must be positive.");
        if (options.CatalogCacheDuration < TimeSpan.Zero) failures.Add("Maxio:CatalogCacheDuration must not be negative.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
