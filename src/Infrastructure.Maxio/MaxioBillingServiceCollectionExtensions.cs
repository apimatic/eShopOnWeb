using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    // The API key is the user name; Maxio documents this literal as the password.
    private const string BasicAuthPassword = "x";

    /// <summary>
    /// Registers <see cref="ISubscriptionBillingService"/>. The host must also register
    /// <see cref="IBillingClaimStore"/> and <see cref="IUserEmailLookup"/>.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>().Bind(section).ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();

        // The callback runs once, when the client is first resolved, so a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = BasicAuthPassword };
                options.Environment = ServerEnvironment.Us;
                if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
                else
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }

                // Per attempt, and reads only: writes set their own limits and are never resent.
                options.Timeout = TimeSpan.FromSeconds(5);
                options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(500) };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a singleton, so without this a DNS change would go unnoticed until a restart.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false
            });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<ClaimedWriter>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }
}
