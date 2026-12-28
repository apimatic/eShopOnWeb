using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional override; used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Fails fast (host refuses to start); never echoes values.</summary>
    public void Validate()
    {
        Require(ApiKey, $"{SectionName}:ApiKey");
        Require(Subdomain, $"{SectionName}:Subdomain");
        Require(ProductFamilyHandle, $"{SectionName}:ProductFamilyHandle");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute URL when set.");
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"{key} is not configured. Set it via user-secrets or environment (e.g. Maxio__{key[(key.IndexOf(':') + 1)..]}).");
    }
}
