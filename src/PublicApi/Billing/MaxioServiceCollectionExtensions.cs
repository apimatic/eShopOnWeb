using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    // Per attempt; GET/PUT/DELETE may be retried (MaxRetries), POST never is.
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: the host refuses to start with a missing or blank setting.
        Require(settings.ApiKey, "Maxio:ApiKey");
        Require(settings.Subdomain, "Maxio:Subdomain");
        Require(settings.Environment, "Maxio:Environment");
        if (!Enum.TryParse<MaxioRegion>(settings.Environment!.Trim(), ignoreCase: true, out var region))
        {
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        }
        if (settings.BaseUrl is not null)
        {
            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                throw new InvalidOperationException("Maxio:BaseUrl is set but blank; remove it or give a URL.");
            }
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Environment = region == MaxioRegion.Eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Timeout = AttemptTimeout;
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // verbatim override of the API base address
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Configuration value '{key}' is required for billing (set it with user-secrets or the environment).");
        }
    }

    private enum MaxioRegion { Us, Eu }
}
