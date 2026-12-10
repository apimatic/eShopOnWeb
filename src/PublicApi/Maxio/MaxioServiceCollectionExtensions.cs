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
    // Maxio documents the Basic-auth password for API keys as the constant "x".
    private const string ApiKeyPassword = "x";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        Validate(settings);

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = ApiKeyPassword };
            options.Timeout = TimeSpan.FromSeconds(10);            // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions { LogRequestBody = false };   // bodies carry personal data

            var isEu = string.Equals(settings.Environment, "eu", StringComparison.OrdinalIgnoreCase);
            options.Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us;

            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;   // verbatim override
            if (isEu)
            {
                if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
                else options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            else
            {
                if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
                else options.Server.Production.Us.Site = settings.Subdomain!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<MaxioGateway>();
        return services;
    }

    /// <summary>Fails startup, naming the offending key (never a value).</summary>
    private static void Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(s.Environment)
            || !(s.Environment.Equals("us", StringComparison.OrdinalIgnoreCase) || s.Environment.Equals("eu", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Maxio:Environment is not configured or is not 'US' or 'EU'.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).");
    }
}
