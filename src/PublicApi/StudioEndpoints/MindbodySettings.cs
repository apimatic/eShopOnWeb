using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional. When set, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a required value is missing or blank. Never echoes a value.</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Mindbody settings are not configured: {string.Join(", ", missing)}. Set them with user-secrets or your secret store.");
        }

        if (!int.TryParse(SiteId, out _))
        {
            throw new InvalidOperationException("Mindbody:SiteId must be a whole number.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Mindbody:BaseUrl, when set, must be an absolute URL.");
        }
    }
}
