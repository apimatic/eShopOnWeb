using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings read from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Fails fast at startup when a setting is missing.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        ParseEnvironment();
    }

    public bool IsEu => ParseEnvironment() == "eu";

    private string ParseEnvironment()
    {
        var env = (Environment ?? "").Trim().ToLowerInvariant();
        return env switch
        {
            "us" => "us",
            "eu" => "eu",
            _ => throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.")
        };
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(15);
            if (settings.IsEu)
            {
                options.Environment = ServerEnvironment.Eu;
                if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Eu.Site = settings.Subdomain;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Us.Site = settings.Subdomain;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
        });
        services.AddScoped<BillingService>();
        return services;
    }
}
