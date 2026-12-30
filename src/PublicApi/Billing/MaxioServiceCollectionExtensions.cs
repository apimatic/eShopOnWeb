using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The configure callback runs once, when the singleton client is first resolved:
        // a rotated key therefore needs a process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                // Maxio Basic auth: the API key is the username, the password is the fixed protocol value "x".
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15);            // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };   // reads only; writes pass MaxRetries = 0
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    var url = s.BaseUrl.Trim();
                    if (url.EndsWith('/')) url = url.TrimEnd('/');
                    options.Server.Production.Us.BaseUrl = url;
                    options.Server.Production.Eu.BaseUrl = url;
                }
                else
                {
                    options.Server.Production.Us.Site = s.Subdomain!;
                    options.Server.Production.Eu.Site = s.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Turns>();
        services.AddScoped<ISubscriberResolver, SubscriberResolver>();
        services.AddScoped<IMaxioBillingService, MaxioBillingService>();
        return services;
    }
}
