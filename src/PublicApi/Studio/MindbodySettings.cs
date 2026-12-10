using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The <c>Mindbody:</c> configuration section. Nothing is defaulted: the values come from configuration
/// (user-secrets in development, the environment or a secret store elsewhere).
/// </summary>
public class MindbodySettings
{
    public const string CONFIG_NAME = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API's base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws, naming the missing key (never its value), so the host refuses to start.</summary>
    public void Validate()
    {
        Require(ApiKey, nameof(ApiKey));
        Require(SiteId, nameof(SiteId));
        Require(Username, nameof(Username));
        Require(Password, nameof(Password));
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException($"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute http(s) URL when set.");
        }
    }

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{CONFIG_NAME}:{name} is not configured. Set it with user-secrets, the environment or your secret store before starting the app.");
    }
}
