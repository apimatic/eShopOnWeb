using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Values come from the
/// deployment's secret store/user-secrets; none are stored in this repository.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string Subdomain { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim API base URL; overrides the subdomain-derived URL when set.</summary>
    public string? BaseUrl { get; set; }
}
