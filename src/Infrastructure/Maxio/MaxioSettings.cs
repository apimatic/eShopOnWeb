using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Collection method sent on subscribe (remittance, invoice, automatic, prepaid). Default remittance:
    /// the customer is invoiced, so no card is needed. Which values a site accepts depends on its billing architecture.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt HTTP timeout for reads.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(8);
    /// <summary>Total budget for one endpoint call (all Maxio calls it makes).</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Hard ceiling on pages walked per list; a list cut here is flagged Truncated.</summary>
    public int MaxPages { get; set; } = 25;
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) errors.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.Subdomain) && string.IsNullOrWhiteSpace(o.BaseUrl))
            errors.Add("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) errors.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")))
            errors.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(o.PaymentCollectionMethod, out _))
            errors.Add("Maxio:PaymentCollectionMethod must be one of: remittance, invoice, automatic, prepaid.");
        if (o.MaxPages < 1) errors.Add("Maxio:MaxPages must be at least 1.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
