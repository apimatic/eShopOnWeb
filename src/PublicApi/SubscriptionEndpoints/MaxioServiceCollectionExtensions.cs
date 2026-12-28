using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    private const string HttpClientName = "Maxio";

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();   // host refuses to boot on a missing/blank credential
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // Built once, on first resolution: a rotated key needs a process restart.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            s.TryGetEnvironment(out var env);

            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = env,
                BasicAuth = new BasicAuthCredentials { Username = s.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(s.AttemptTimeoutSeconds),
                // Only reads may be resent by the SDK; writes are settled by Converge.
                Retry = new RetryOptions
                {
                    IdempotentMethods = new[] { HttpMethod.Get, HttpMethod.Head }
                },
                // Request bodies carry shopper e-mail/name: never log them.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false
                },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };

            if (env == MaxioAdvancedBilling.Servers.ServerEnvironment.Eu)
                options.Server.Production.Eu.Site = s.Subdomain;
            else
                options.Server.Production.Us.Site = s.Subdomain;

            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
            {
                // Optional override: used verbatim instead of deriving from the subdomain.
                if (env == MaxioAdvancedBilling.Servers.ServerEnvironment.Eu)
                    options.Server.Production.Eu.BaseUrl = s.BaseUrl;
                else
                    options.Server.Production.Us.BaseUrl = s.BaseUrl;
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
