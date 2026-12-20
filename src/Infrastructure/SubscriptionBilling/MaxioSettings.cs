using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section; values come from environment/user-secrets.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string Subdomain { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim API base address override (for test doubles or other sites).</summary>
    public string? BaseUrl { get; set; }
}
