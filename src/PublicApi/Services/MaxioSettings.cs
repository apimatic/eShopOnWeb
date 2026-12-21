using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Services;

/// <summary>
/// Binding target for the <c>Maxio</c> configuration section.
/// Values are supplied by user-secrets (or an equivalent secret store); never by a repository file.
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

    /// <summary>Optional verbatim API base URL override; wins over the subdomain when present.</summary>
    public string? BaseUrl { get; set; }
}
