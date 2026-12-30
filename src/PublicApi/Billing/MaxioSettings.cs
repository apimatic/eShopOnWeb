using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public bool IsEu => string.Equals(Environment?.Trim(), "Eu", StringComparison.OrdinalIgnoreCase);

    public static MaxioSettings LoadAndValidate(IConfiguration configuration)
    {
        var s = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(s.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(s.Environment)
            || !(string.Equals(s.Environment.Trim(), "Us", StringComparison.OrdinalIgnoreCase) || s.IsEu))
            throw new InvalidOperationException("Maxio:Environment must be configured as 'Us' or 'Eu'.");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl, when set, must be an absolute URL.");
        return s;
    }
}
