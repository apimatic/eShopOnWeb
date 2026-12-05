using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Bound from the "Maxio:" configuration section. No value is hard-coded.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing or blank.");
        }
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing or blank (and 'Maxio:BaseUrl' is not set).");
        }
        settings.ResolveEnvironment(); // fails fast on an unrecognised value
        return settings;
    }

    public ServerEnvironment ResolveEnvironment()
    {
        var value = Environment?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return ServerEnvironment.Us;
        }
        return value.ToLowerInvariant() switch
        {
            "eu" => ServerEnvironment.Eu,
            // The SDK declares only Us and Eu; sandbox sites are hosted on the Us environment.
            "us" or "sandbox" or "test" or "production" => ServerEnvironment.Us,
            _ => throw new InvalidOperationException("Configuration value 'Maxio:Environment' is not recognised (expected US or EU).")
        };
    }

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        options.Environment = ResolveEnvironment();
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!, Password = "x" };
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            // used verbatim as the API's base address
            options.Server.Production.Us.BaseUrl = BaseUrl;
            options.Server.Production.Eu.BaseUrl = BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = Subdomain!;
            options.Server.Production.Eu.Site = Subdomain!;
        }
        options.Timeout = TimeSpan.FromSeconds(15);
    }
}
