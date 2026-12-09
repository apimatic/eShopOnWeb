using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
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
        var settings = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        return settings;
    }

    /// <summary>Refuses to start the host when a setting is missing or malformed (names only, never values).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (!string.Equals(Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
    }
}
