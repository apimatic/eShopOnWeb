using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: every part of the credential is checked on its own.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or host configuration.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or host configuration.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it with user-secrets or host configuration.");

        var isEu = settings.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase);
        if (!isEu && !settings.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SECTION));

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10);
                options.Retry = new RetryOptions { MaxRetries = 2 };
                if (isEu)
                {
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                        options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                        options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<ClaimStore>();
        services.AddSingleton<MaxioGateway>();
        return services;
    }
}
