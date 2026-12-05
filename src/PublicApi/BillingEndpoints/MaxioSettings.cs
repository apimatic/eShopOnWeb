using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Maxio settings, bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers one singleton Maxio client. Refuses to start when a required setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it to US or EU.");

        ServerEnvironment environment;
        if (string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Us;
        else if (string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Eu;
        else
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        string? baseUrl = null;
        if (settings.BaseUrl is not null && settings.BaseUrl.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                throw new InvalidOperationException("Maxio:BaseUrl is set but blank.");
            baseUrl = settings.BaseUrl;
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10);
            if (environment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        // Resolve now so a bad configuration stops the host before it serves traffic.
        return services;
    }
}
