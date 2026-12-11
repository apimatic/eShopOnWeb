using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional. Plan used when a subscribe request names none.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// Optional. Collection method sent on new subscriptions (e.g. remittance, invoice, automatic, prepaid).
    /// Defaults to "remittance" so plans that do not require a payment method subscribe without card capture.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) errors.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) errors.Add("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(o.Subdomain)) errors.Add("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).");
        }
        else if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
        {
            errors.Add("Maxio:BaseUrl must be an absolute URL.");
        }
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(o.PaymentCollectionMethod, out _))
            errors.Add("Maxio:PaymentCollectionMethod is not a known collection method.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
