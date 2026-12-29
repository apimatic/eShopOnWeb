using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string Subdomain { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional. How new subscriptions are collected: "remittance" (invoice, no card; default), "automatic", "prepaid", "invoice" (statement sites). Empty = send nothing.</summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt HTTP timeout.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for everything one inbound request does against Maxio.</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Maxio:ApiKey is not configured";
        if (string.IsNullOrWhiteSpace(s.Subdomain)) return "Maxio:Subdomain is not configured";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) return "Maxio:ProductFamilyHandle is not configured";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            return "Maxio:BaseUrl must be an absolute http(s) URL when set";
        return null;
    }
}
