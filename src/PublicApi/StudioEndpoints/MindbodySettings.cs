using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. Nothing here has a default.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    [Required(AllowEmptyStrings = false)] public string? ApiKey { get; set; }
    [Required(AllowEmptyStrings = false)] public string? SiteId { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Username { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Password { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodySettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey) && !string.IsNullOrWhiteSpace(s.SiteId)
        && !string.IsNullOrWhiteSpace(s.Username) && !string.IsNullOrWhiteSpace(s.Password)
        && (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _));
}
