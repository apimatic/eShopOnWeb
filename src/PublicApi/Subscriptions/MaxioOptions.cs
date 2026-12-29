using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Basic-auth username). Keep in user-secrets / a secret store.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain; used to derive the API host unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this deployment offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address override; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional payment_collection_method sent on subscribe: automatic, remittance, prepaid or invoice
    /// (which are valid depends on the Maxio site's architecture). Unset = the site default.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Optional hosting region: "Us" (default) or "Eu".</summary>
    public string? Environment { get; set; }
}

public class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions o)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            failures.Add("Maxio:ApiKey is not configured (set it via user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                failures.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        }
        else if (string.IsNullOrWhiteSpace(o.Subdomain))
            failures.Add("Maxio:Subdomain is not configured (or set Maxio:BaseUrl).");
        if (!string.IsNullOrWhiteSpace(o.Environment) &&
            !string.Equals(o.Environment, "Us", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(o.Environment, "Eu", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be Us or Eu.");
        if (!string.IsNullOrWhiteSpace(o.PaymentCollectionMethod) &&
            !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(o.PaymentCollectionMethod, out _))
            failures.Add("Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
