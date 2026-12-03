using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section. No value is ever hard-coded.</summary>
public class MindbodyOptions
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws when a required part of the credential is missing or blank.</summary>
    public static void Validate(MindbodyOptions o)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(o.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(o.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(o.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException("Missing Mindbody settings: " + string.Join(", ", missing));
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            throw new InvalidOperationException("Mindbody:BaseUrl must be an absolute http(s) address.");
    }
}
