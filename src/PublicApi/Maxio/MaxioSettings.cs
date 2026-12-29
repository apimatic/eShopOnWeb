using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section (user-secrets / environment / secret store).
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (Maxio:ApiKey). Secret: never put it in appsettings.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Maxio site subdomain (Maxio:Subdomain).</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family whose plans are offered (Maxio:ProductFamilyHandle).</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional API base address override (Maxio:BaseUrl); used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioSettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.Subdomain)
        && !string.IsNullOrWhiteSpace(s.ProductFamilyHandle)
        && (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _));
}
