using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>Bound from the <c>Maxio:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Secret. Supply via user-secrets / environment (Maxio__ApiKey), never a file in the repo.</summary>
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>Optional. Plan used when a subscribe request names none.</summary>
    public string? DefaultPlanHandle { get; set; }
    public const string DefaultPaymentCollectionMethod = "remittance";
    /// <summary>Optional. automatic | remittance | prepaid | invoice (must be valid for the site architecture). Default remittance: no card required.</summary>
    public string? PaymentCollectionMethod { get; set; }
    /// <summary>Optional. "Us" (default) or "Eu".</summary>
    public string? Environment { get; set; }

    /// <summary>Returns the configuration keys that are missing or invalid (names only, never values).</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SectionName}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            problems.Add($"{SectionName}:Subdomain is not configured");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) problems.Add($"{SectionName}:ProductFamilyHandle is not configured");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add($"{SectionName}:BaseUrl is not an absolute http(s) URL");
        if (!string.IsNullOrWhiteSpace(Environment) &&
            !(Environment.Equals("Us", StringComparison.OrdinalIgnoreCase) || Environment.Equals("Eu", StringComparison.OrdinalIgnoreCase)))
            problems.Add($"{SectionName}:Environment must be Us or Eu");
        if (!string.IsNullOrWhiteSpace(PaymentCollectionMethod) &&
            !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(PaymentCollectionMethod.ToLowerInvariant(), out _))
            problems.Add($"{SectionName}:PaymentCollectionMethod is not a known collection method");
        return problems;
    }
}
