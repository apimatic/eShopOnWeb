using System;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = new MaxioSettings
        {
            ApiKey = configuration[$"{SectionName}:ApiKey"],
            Subdomain = configuration[$"{SectionName}:Subdomain"],
            Environment = configuration[$"{SectionName}:Environment"],
            BaseUrl = configuration[$"{SectionName}:BaseUrl"],
        };
        s.Validate();
        return s;
    }

    /// <summary>Fails fast (host refuses to start) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured.");
        ServerEnvironmentValue();
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is not an absolute URL.");
    }

    public ServerEnvironment ServerEnvironmentValue() => Environment!.Trim().ToUpperInvariant() switch
    {
        "US" => ServerEnvironment.Us,
        "EU" => ServerEnvironment.Eu,
        _ => throw new InvalidOperationException("Maxio:Environment must be US or EU."),
    };
}
