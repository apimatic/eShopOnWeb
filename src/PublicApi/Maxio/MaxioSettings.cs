using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section. Secrets (ApiKey) come from user-secrets or the environment,
/// never from a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address instead of deriving it from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioSettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.Subdomain)
        && !string.IsNullOrWhiteSpace(s.ProductFamilyHandle)
        && (string.IsNullOrWhiteSpace(s.BaseUrl)
            || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)));

    public const string ValidationMessage =
        "Maxio configuration is incomplete: Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must be set " +
        "(use dotnet user-secrets or environment variables) and Maxio:BaseUrl, if set, must be an absolute http(s) URL.";
}
