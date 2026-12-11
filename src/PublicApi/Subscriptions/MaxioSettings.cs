using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio" configuration section. No value is hard-coded; secrets come from user-secrets / the deployment's secret store.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ApiKey is not configured.")]
    public string? ApiKey { get; set; }

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:Subdomain is not configured.")]
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ProductFamilyHandle is not configured.")]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional. How subscriptions are billed when no payment method is captured: remittance (Relationship Invoicing sites, default) or invoice (statement-based sites).</summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt timeout of one Maxio call.</summary>
    [Range(1, 120)]
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget of one API request, across all the Maxio calls it makes.</summary>
    [Range(1, 300)]
    public int RequestBudgetSeconds { get; set; } = 30;

    public static bool IsValidBaseUrl(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        (Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp));
}
