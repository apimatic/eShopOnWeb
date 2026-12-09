using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        foreach (var (name, value) in new[]
        {
            ("ApiKey", ApiKey), ("SiteId", SiteId), ("Username", Username), ("Password", Password),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{SECTION}:{name} is not configured. Set it with dotnet user-secrets or the environment before starting the app.");
        }

        if (!int.TryParse(SiteId, out _))
            throw new InvalidOperationException($"{SECTION}:SiteId must be a numeric site id.");

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SECTION}:BaseUrl is set but is not an absolute URL.");
    }
}
