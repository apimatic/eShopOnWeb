using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart(); // refuse to boot on a missing/blank credential

        // The client's options are built once, when it is first resolved (secret rotation = restart).
        services.AddMaxioAdvancedBillingClient(o =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                o.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                o.Timeout = TimeSpan.FromSeconds(s.AttemptTimeoutSeconds);
                o.Logging = o.Logging with { LogRequestBody = false }; // bodies carry customer names/emails
                if (!string.IsNullOrWhiteSpace(s.BaseUrl)) o.Server.Production.Us.BaseUrl = s.BaseUrl!;
                else o.Server.Production.Us.Site = s.Subdomain!;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.TryAddSingleton<Turns>();
        services.TryAddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
