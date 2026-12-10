using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override; used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        foreach (var (name, value) in new[]
        {
            (nameof(ApiKey), ApiKey), (nameof(SiteId), SiteId), (nameof(Username), Username), (nameof(Password), Password),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{SectionName}:{name} is not configured. Set it through user-secrets or the deployment configuration.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException($"{SectionName}:BaseUrl is not an absolute http(s) URL.");
    }
}
