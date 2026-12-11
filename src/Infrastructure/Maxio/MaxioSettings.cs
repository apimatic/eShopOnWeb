using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the "Maxio" configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio:ApiKey (HTTP Basic username; the password is the literal "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio:Subdomain, the Maxio site.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Maxio:ProductFamilyHandle, the family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Maxio:BaseUrl, optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio:PaymentCollectionMethod, optional: automatic | remittance | prepaid | invoice. Which values are valid
    /// depends on the Maxio site's architecture. Defaults to remittance so a subscription can be created without
    /// capturing a card (the seeded plans do not require a payment method); set it to an empty value to send none
    /// (Maxio then assumes automatic collection, which needs a payment method on file).
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt HTTP timeout, seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for a read operation, seconds (whole call incl. retries).</summary>
    public int ReadBudgetSeconds { get; set; } = 15;

    /// <summary>Total budget for a write operation, seconds.</summary>
    public int WriteBudgetSeconds { get; set; } = 30;

    /// <summary>Maximum number of plan-list pages walked before the listing is reported incomplete.</summary>
    public int MaxPlanPages { get; set; } = 10;

    /// <summary>A Pending claim older than this with nothing at the provider is considered abandoned and may be retaken.</summary>
    public int StaleClaimSeconds { get; set; } = 120;
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) failures.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(options.Subdomain)) failures.Add("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle)) failures.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl)
            && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            failures.Add("Maxio:BaseUrl, when set, must be an absolute URL.");
        if (!string.IsNullOrWhiteSpace(options.PaymentCollectionMethod)
            && !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(options.PaymentCollectionMethod, out _))
            failures.Add("Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.");
        if (options.AttemptTimeoutSeconds <= 0 || options.ReadBudgetSeconds <= 0 || options.WriteBudgetSeconds <= 0
            || options.MaxPlanPages <= 0 || options.StaleClaimSeconds <= 0)
            failures.Add("Maxio timeout/paging settings must be positive.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
