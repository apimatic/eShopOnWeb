using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total time one HTTP request may spend talking to Mindbody (all calls, retries and claim waits).</summary>
    public int RequestBudgetSeconds { get; set; } = 20;

    public static string? Validate(MindbodySettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Mindbody:ApiKey is not configured";
        if (string.IsNullOrWhiteSpace(s.SiteId)) return "Mindbody:SiteId is not configured";
        if (string.IsNullOrWhiteSpace(s.Username)) return "Mindbody:Username is not configured";
        if (string.IsNullOrWhiteSpace(s.Password)) return "Mindbody:Password is not configured";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            return "Mindbody:BaseUrl is not an absolute http(s) URL";
        if (s.RequestBudgetSeconds < 1) return "Mindbody:RequestBudgetSeconds must be positive";
        return null;
    }
}
