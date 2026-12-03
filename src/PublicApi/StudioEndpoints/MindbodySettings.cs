using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the "Mindbody" configuration section.</summary>
public class MindbodySettings
{
    public const string CONFIG_NAME = "Mindbody";

    [Required(AllowEmptyStrings = false)] public string? ApiKey { get; set; }
    [Required(AllowEmptyStrings = false)] public string? SiteId { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Username { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Password { get; set; }

    /// <summary>Optional: when set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}
