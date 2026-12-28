using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        // Fail fast: the host refuses to start when a Maxio setting is missing or blank.
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        var problem = MaxioSettings.Validate(settings);
        if (problem is not null) throw new InvalidOperationException(problem);

        services.AddSingleton(Options.Create(settings));

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = settings.AttemptTimeout;
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                else
                    options.Server.Production.Us.Site = settings.Subdomain!;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
