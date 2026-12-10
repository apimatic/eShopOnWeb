using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the "Maxio:" configuration section (keys: ApiKey, Subdomain, Environment, BaseUrl).
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        // Every part is checked: a blank is not a missing one. Values are never echoed.
        foreach (var (key, value) in new[]
        {
            ("Maxio:ApiKey", s.ApiKey), ("Maxio:Subdomain", s.Subdomain), ("Maxio:Environment", s.Environment)
        })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{key} is not configured. Set it via user-secrets or environment before starting the app.");
        }
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl.Replace("{site}", "x"), UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        return s;
    }
}
