using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio" configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>Optional. How new subscriptions are collected: remittance (default; invoiced, no card capture), invoice, automatic or prepaid. Must be valid for the site architecture.</summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt timeout (seconds).</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;
    /// <summary>Budget for one whole service call, all SDK calls included (seconds).</summary>
    public int CallBudgetSeconds { get; set; } = 30;
    public int PageSize { get; set; } = 100;
    public int MaxPages { get; set; } = 10;
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            errors.Add("Maxio:ApiKey is not configured (set it via user-secrets or the Maxio__ApiKey environment variable).");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle))
            errors.Add("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(o.Subdomain))
                errors.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        }
        else if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https"))
        {
            errors.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        }
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(o.PaymentCollectionMethod, out _))
            errors.Add("Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.");
        if (o.AttemptTimeoutSeconds < 1 || o.CallBudgetSeconds < 1 || o.PageSize is < 1 or > 200 || o.MaxPages < 1)
            errors.Add("Maxio timeout/paging settings are out of range.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
