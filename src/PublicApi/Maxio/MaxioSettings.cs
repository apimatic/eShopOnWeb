using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// How new subscriptions are collected: remittance (default; no card needed), invoice, prepaid or automatic.
    /// Must be a method the Maxio site's billing architecture allows.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt timeout for each Maxio request.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for one endpoint call (all Maxio requests it makes).</summary>
    public int CallBudgetSeconds { get; set; } = 30;
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) missing.Add("Maxio:ApiKey");
        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle)) missing.Add("Maxio:ProductFamilyHandle");
        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
            missing.Add("Maxio:Subdomain (required unless Maxio:BaseUrl is set)");
        if (missing.Count > 0)
            return ValidateOptionsResult.Fail("Maxio configuration is missing: " + string.Join(", ", missing));

        if (!string.IsNullOrWhiteSpace(options.BaseUrl) &&
            !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
            return ValidateOptionsResult.Fail("Maxio:BaseUrl must be an absolute http(s) URL.");
        if (MaxioSubscriptionService.ParseCollectionMethod(options.PaymentCollectionMethod) is null)
            return ValidateOptionsResult.Fail("Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.");
        if (options.AttemptTimeoutSeconds <= 0 || options.CallBudgetSeconds <= 0)
            return ValidateOptionsResult.Fail("Maxio timeouts must be positive.");
        return ValidateOptionsResult.Success;
    }
}
