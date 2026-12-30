using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        services.AddOptions<MaxioSettings>().Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The options object is built once when the singleton client is first resolved:
        // a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = section.Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(s.AttemptTimeoutSeconds);
                options.Retry = new RetryOptions { MaxRetries = 2 };
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    // Used verbatim, whichever environment is selected.
                    options.Server.Production.Us.BaseUrl = s.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = s.BaseUrl!;
                }
                options.Server.Production.Us.Site = s.Subdomain!;
                options.Server.Production.Eu.Site = s.Subdomain!;
                // Request bodies carry customer data: never log them.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        services.AddScoped<ICallerResolver, CallerResolver>();
        return services;
    }
}
