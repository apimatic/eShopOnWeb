using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = "";

    /// <summary>Site subdomain; ignored when BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = "";

    /// <summary>Optional override used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout toward Maxio.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Deadline for one whole operation (may span several Maxio calls).</summary>
    public int OperationBudgetSeconds { get; set; } = 45;

    public static bool IsValid(MaxioOptions o) =>
        !string.IsNullOrWhiteSpace(o.ApiKey)
        && !string.IsNullOrWhiteSpace(o.ProductFamilyHandle)
        && (!string.IsNullOrWhiteSpace(o.BaseUrl) || !string.IsNullOrWhiteSpace(o.Subdomain));
}
