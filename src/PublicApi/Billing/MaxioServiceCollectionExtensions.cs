using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of one Maxio call; the service adds a whole-call budget on top.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: every part of the credential/location must be present.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or the environment.");
        if (!TryParseEnvironment(settings.Environment, out var environment))
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU' (case-insensitive).");

        services.AddSingleton(settings);
        services.AddSingleton<Converge>();
        services.AddScoped<MaxioBillingService>();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Environment = environment;
            options.Timeout = AttemptTimeout;
            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
            if (environment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        return services;
    }

    private static bool TryParseEnvironment(string? value, out ServerEnvironment environment)
    {
        environment = ServerEnvironment.Us;
        if (string.IsNullOrWhiteSpace(value)) return false;
        switch (value.Trim().ToLowerInvariant())
        {
            case "us": environment = ServerEnvironment.Us; return true;
            case "eu": environment = ServerEnvironment.Eu; return true;
            default: return false;
        }
    }
}
