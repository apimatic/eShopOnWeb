using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the "Mindbody:" configuration section. No value is ever hard-coded.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    [Required(AllowEmptyStrings = false)] public string? ApiKey { get; set; }
    [Required(AllowEmptyStrings = false)] public string? SiteId { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Username { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodySettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey) && int.TryParse(s.SiteId, out _) &&
        !string.IsNullOrWhiteSpace(s.Username) && !string.IsNullOrWhiteSpace(s.Password) &&
        (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _));
}
