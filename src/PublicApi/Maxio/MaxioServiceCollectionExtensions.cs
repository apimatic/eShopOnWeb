using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Hooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
        var problem = MaxioSettings.Validate(settings);
        if (problem != null)
        {
            // Fail fast: refuse to start instead of failing with AuthSchemeException on first call.
            throw new InvalidOperationException(problem + ". Set it via user-secrets or environment (Maxio__...).");
        }
        settings.BaseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        services.AddSingleton(Options.Create(settings));

        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Options are captured once when the singleton is first resolved; key rotation needs a restart.
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
            options.Server.Production.Us.Site = settings.Subdomain.Trim();
            if (settings.BaseUrl != null)
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            // Never log request bodies (customer PII). Logging.LoggerFactory is filled from the container.
            options.Logging = options.Logging with { LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<StripedTurns>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
