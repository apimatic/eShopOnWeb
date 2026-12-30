using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Values come from user-secrets (development),
/// environment variables (<c>Maxio__ApiKey</c>, ...) or a secret store — never from a committed file.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (HTTP Basic user name; the password is the literal "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; the API base address is derived from it unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// <c>Maxio:PaymentCollectionMethod</c> — how new subscriptions collect payment. The storefront does not capture
    /// cards, so the default is <c>remittance</c> (Maxio issues invoices; no automatic charge). Valid values depend on
    /// the site's architecture: <c>remittance</c>/<c>automatic</c>/<c>prepaid</c> on Relationship Invoicing sites,
    /// <c>invoice</c>/<c>automatic</c> on legacy statement-based sites. Blank sends nothing (the site default).
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary><c>Maxio:AttemptTimeoutSeconds</c> — bound on one HTTP attempt to Maxio.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary><c>Maxio:OperationBudgetSeconds</c> — bound on everything one API request does against Maxio (all calls, retries and backoff).</summary>
    public int OperationBudgetSeconds { get; set; } = 30;

    /// <summary><c>Maxio:ReconcileTimeoutSeconds</c> — bound on the re-read that settles a write whose outcome was unclear.</summary>
    public int ReconcileTimeoutSeconds { get; set; } = 15;

    /// <summary><c>Maxio:CatalogCacheSeconds</c> — how long the plan catalog is reused before it is re-read (0 disables caching).</summary>
    public int CatalogCacheSeconds { get; set; } = 60;

    internal bool HasBaseUrlOverride => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Refuses to start the host when the Maxio settings are unusable. Messages name the missing key, never a value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, the Maxio__ApiKey environment variable or your secret store.");

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured.");

        if (options.HasBaseUrlOverride)
        {
            if (!Uri.TryCreate(options.BaseUrl!.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when it is set.");
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        }
        else if (Uri.CheckHostName(options.Subdomain.Trim() + ".example.com") != UriHostNameType.Dns)
        {
            failures.Add("Maxio:Subdomain must be a bare subdomain label (for example 'my-site'), not a URL.");
        }

        if (!string.IsNullOrWhiteSpace(options.PaymentCollectionMethod)
            && !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(options.PaymentCollectionMethod.Trim(), out _))
            failures.Add("Maxio:PaymentCollectionMethod must be one of: remittance, automatic, prepaid, invoice (or blank).");

        if (options.AttemptTimeoutSeconds <= 0)
            failures.Add("Maxio:AttemptTimeoutSeconds must be positive.");
        if (options.OperationBudgetSeconds <= 0)
            failures.Add("Maxio:OperationBudgetSeconds must be positive.");
        if (options.ReconcileTimeoutSeconds <= 0)
            failures.Add("Maxio:ReconcileTimeoutSeconds must be positive.");
        if (options.CatalogCacheSeconds < 0)
            failures.Add("Maxio:CatalogCacheSeconds must not be negative.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
