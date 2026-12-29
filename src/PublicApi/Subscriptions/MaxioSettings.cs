using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio" configuration section.
/// Keys: Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle, Maxio:BaseUrl (optional override).
/// Maxio:DefaultPlanHandle is optional: the plan used when a subscribe request names none.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
    public string? DefaultPlanHandle { get; set; }

    /// <summary>Per-attempt timeout of one Maxio HTTP call.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Whole-operation budget of a read endpoint.</summary>
    public TimeSpan ReadBudget { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Whole-operation budget of a write endpoint (several Maxio calls).</summary>
    public TimeSpan WriteBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Returns the validation failures; empty when valid. Never echoes values.</summary>
    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            return "Maxio:ApiKey is not configured (set it with user-secrets or the host's configuration).";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle))
            return "Maxio:ProductFamilyHandle is not configured.";
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(s.Subdomain))
                return "Maxio:Subdomain is not configured (or set Maxio:BaseUrl).";
        }
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "Maxio:BaseUrl must be an absolute http(s) URL.";
        }
        return null;
    }
}
