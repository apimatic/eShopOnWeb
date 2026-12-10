using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override; used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Refuses to start the host when a required setting is missing/blank. Never echoes values.</summary>
    public void ValidateOrThrow()
    {
        foreach (var (key, value) in new[]
                 {
                     ("Mindbody:ApiKey", ApiKey), ("Mindbody:SiteId", SiteId),
                     ("Mindbody:Username", Username), ("Mindbody:Password", Password)
                 })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{key} is not configured. Set it via user-secrets or the host's configuration.");
        }
        if (!int.TryParse(SiteId, out _))
            throw new InvalidOperationException("Mindbody:SiteId must be a number.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Mindbody:BaseUrl must be an absolute URL when set.");
    }
}
