using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The "Maxio:" configuration section.</summary>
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
        // Fail fast at startup; never echo values.
        if (string.IsNullOrWhiteSpace(s.ApiKey)) throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(s.Subdomain)) throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(s.Environment)) throw new InvalidOperationException("Maxio:Environment is not configured.");
        s.Environment = s.Environment.Trim();
        if (!s.Environment.Equals("US", StringComparison.OrdinalIgnoreCase) && !s.Environment.Equals("EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        return s;
    }
}

public static class MaxioRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(o =>
        {
            var eu = settings.Environment!.Equals("EU", StringComparison.OrdinalIgnoreCase);
            o.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            o.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            var hasBase = !string.IsNullOrWhiteSpace(settings.BaseUrl);
            if (eu)
            {
                o.Server.Production.Eu.Site = settings.Subdomain!;
                if (hasBase) o.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                o.Server.Production.Us.Site = settings.Subdomain!;
                if (hasBase) o.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            }
            o.Timeout = TimeSpan.FromSeconds(15);
            o.Retry = new RetryOptions { MaxRetries = 2 };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
