using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Bound from the "Maxio:" configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ApiKey is not configured")]
    public string? ApiKey { get; set; }

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:Subdomain is not configured")]
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ProductFamilyHandle is not configured")]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for each Maxio call.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Whole-operation budget for one endpoint request.</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Hard stop when paging the plan list.</summary>
    public int MaxPlanPages { get; set; } = 10;
}
