using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section. Nothing here has a default value.</summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    /// <summary>Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; init; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName);
        return new MaxioSettings
        {
            ApiKey = s["ApiKey"] ?? "",
            Subdomain = s["Subdomain"] ?? "",
            ProductFamilyHandle = s["ProductFamilyHandle"] ?? "",
            BaseUrl = string.IsNullOrWhiteSpace(s["BaseUrl"]) ? null : s["BaseUrl"],
        };
    }

    /// <summary>Throws (naming the key, never the value) so the host refuses to start misconfigured.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (BaseUrl is null)
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                 || BaseUrl.Contains('{') || BaseUrl.Contains('}'))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL without placeholders.");
        }
    }
}
