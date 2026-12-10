using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: refuse to start when a credential part is missing or blank (names only, never values).
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or your secret store.");

        var environment = ParseEnvironment(settings.Environment);
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = environment;
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (baseUrl is not null)
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            options.Timeout = TimeSpan.FromSeconds(20);              // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };     // only idempotent verbs are resent
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Converge>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }

    private static ServerEnvironment ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return ServerEnvironment.Us;
        return value.Trim().ToLowerInvariant() switch
        {
            "us" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment is not recognised; expected 'US' or 'EU'."),
        };
    }
}
