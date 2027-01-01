using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the "Maxio" configuration section. Nothing here has a default value.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional. Collection method for new subscriptions; plans here need no card, so invoice-style collection is used.
    /// "remittance" suits Relationship Invoicing sites, "invoice" legacy statement sites.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) errors.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.Subdomain)) errors.Add("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) errors.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            errors.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        if (string.IsNullOrWhiteSpace(o.PaymentCollectionMethod) ||
            !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(o.PaymentCollectionMethod, out _))
            errors.Add("Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
