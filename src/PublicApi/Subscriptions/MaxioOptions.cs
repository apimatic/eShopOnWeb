using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings for the Maxio Advanced Billing integration. Every value is supplied by
/// configuration (environment variables loaded into .NET user-secrets); none has a default.
/// </summary>
public sealed class MaxioOptions
{
    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string Subdomain { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim base-URL override; when blank the subdomain-derived URL is used.</summary>
    public string? BaseUrl { get; set; }
}
