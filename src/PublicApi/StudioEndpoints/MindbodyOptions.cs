using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Settings from the <c>Mindbody:</c> configuration section (keys ApiKey, SiteId, Username, Password, BaseUrl).
/// The values come from user-secrets / environment / the deployment's secret store, never from the repository.
/// </summary>
public class MindbodyOptions
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static IEnumerable<string> Validate(MindbodyOptions o)
    {
        // Every part of the credential is checked on its own: a blank part is not a missing one.
        if (string.IsNullOrWhiteSpace(o.ApiKey)) yield return "Mindbody:ApiKey is not configured.";
        if (string.IsNullOrWhiteSpace(o.SiteId)) yield return "Mindbody:SiteId is not configured.";
        if (string.IsNullOrWhiteSpace(o.Username)) yield return "Mindbody:Username is not configured.";
        if (string.IsNullOrWhiteSpace(o.Password)) yield return "Mindbody:Password is not configured.";
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            yield return "Mindbody:BaseUrl is not an absolute URL.";
    }
}
