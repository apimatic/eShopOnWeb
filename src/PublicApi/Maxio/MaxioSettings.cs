using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Settings read from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        Require(s.ApiKey, "Maxio:ApiKey");
        Require(s.Subdomain, "Maxio:Subdomain");
        Require(s.Environment, "Maxio:Environment");
        if (!string.Equals(s.Environment!.Trim(), "us", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(s.Environment.Trim(), "eu", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        }
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl, when set, must be an absolute URL.");
        }
        return s;
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} is not configured. Set it via user-secrets or your configuration source before starting the app.");
        }
    }
}
