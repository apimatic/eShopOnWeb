using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section.
/// Secrets (the API key) come from user-secrets in Development and from the environment / a secret
/// store elsewhere — never from a file in the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio Advanced Billing API key (sent as the Basic-auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; selects the site (sandbox or live).</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address instead of
    /// the address derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:AttemptTimeoutSeconds</c> — bound on one HTTP attempt to Maxio.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 15;

    /// <summary><c>Maxio:ReadBudgetSeconds</c> — total bound on a read endpoint's Maxio work (all calls, all retries).</summary>
    public int ReadBudgetSeconds { get; set; } = 30;

    /// <summary><c>Maxio:WriteBudgetSeconds</c> — total bound on a write endpoint's Maxio work (all calls, all retries).</summary>
    public int WriteBudgetSeconds { get; set; } = 45;
}

/// <summary>
/// Validates <see cref="MaxioSettings"/> at host start (registered with <c>ValidateOnStart</c>), so a
/// missing credential stops the app from booting instead of failing the first shopper's request.
/// Messages name the configuration key and never echo a value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, an environment variable (Maxio__ApiKey) or your secret store.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUri)
                 || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        }

        if (settings.AttemptTimeoutSeconds <= 0) failures.Add("Maxio:AttemptTimeoutSeconds must be positive.");
        if (settings.ReadBudgetSeconds <= 0) failures.Add("Maxio:ReadBudgetSeconds must be positive.");
        if (settings.WriteBudgetSeconds <= 0) failures.Add("Maxio:WriteBudgetSeconds must be positive.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
