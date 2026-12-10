using System;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings read from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        return settings;
    }

    /// <summary>Fails fast (host start-up) when a required setting is missing. Never echoes values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey environment variable.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or the Maxio__Subdomain environment variable.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it to 'Us' or 'Eu'.");
        GetServerEnvironment();
    }

    public ServerEnvironment GetServerEnvironment()
    {
        var value = Environment!.Trim();
        if (value.Equals("us", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (value.Equals("eu", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");
    }
}
