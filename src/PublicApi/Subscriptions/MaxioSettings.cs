using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section. Nothing here is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>
    /// Optional. How new subscriptions are collected when no payment method is captured: "remittance"
    /// (Relationship Invoicing sites, the default) or "invoice" (legacy Statements sites).
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            failures.Add("Maxio:ApiKey is not configured (set it with user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
            failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            failures.Add("Maxio:BaseUrl is not an absolute URL.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
