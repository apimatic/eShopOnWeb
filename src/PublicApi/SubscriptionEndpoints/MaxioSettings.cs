using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the "Maxio:" configuration section. Values come from user-secrets / the deployment's
/// configuration provider - never from appsettings files.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    /// <summary>Maxio API key (the Basic-auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioSettings s) => Validate(s) is null;

    /// <summary>Returns a message naming the offending configuration key (never a value), or null when valid.</summary>
    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Maxio:ApiKey is not configured.";
        if (string.IsNullOrWhiteSpace(s.Subdomain)) return "Maxio:Subdomain is not configured.";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) return "Maxio:ProductFamilyHandle is not configured.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl)
            && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            return "Maxio:BaseUrl is not an absolute URL.";
        return null;
    }
}
