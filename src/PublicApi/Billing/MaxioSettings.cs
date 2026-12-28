using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the "Maxio" configuration section. No values live in the repository:
/// supply them via user-secrets, environment variables (Maxio__ApiKey, ...) or a secret store.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Payment collection for new subscriptions: remittance, invoice, prepaid or automatic. Plans here need no
    /// card on file, which Maxio only allows for a non-automatic collection method (remittance on Relationship
    /// Invoicing sites, invoice on legacy Statements sites). Empty = let Maxio apply the site default.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Total time budget for one eShop request that touches Maxio.</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    /// <summary>Per-attempt HTTP timeout for a single Maxio call.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        return settings;
    }

    /// <summary>Fails fast at startup; messages name the key, never the value.</summary>
    public void Validate()
    {
        Require(ApiKey, $"{SectionName}:ApiKey");
        Require(Subdomain, $"{SectionName}:Subdomain");
        Require(ProductFamilyHandle, $"{SectionName}:ProductFamilyHandle");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                 && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute http(s) URL when set.");
        }
        if (!string.IsNullOrWhiteSpace(PaymentCollectionMethod)
            && !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(PaymentCollectionMethod, out _))
            throw new InvalidOperationException($"{SectionName}:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.");
        if (CallBudgetSeconds <= 0 || AttemptTimeoutSeconds <= 0)
            throw new InvalidOperationException($"{SectionName}:CallBudgetSeconds and {SectionName}:AttemptTimeoutSeconds must be positive.");
    }

    private static void Require(string value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"{key} is not configured. Set it via user-secrets, environment variable or your secret store before starting the app.");
    }
}
