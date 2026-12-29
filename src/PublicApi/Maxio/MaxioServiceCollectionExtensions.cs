using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    private const string HttpClientName = "Maxio";

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .ValidateOnStart();
        // Name the offending key at startup (the host refuses to start); never echo values.
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        // Built once when first resolved; a rotated key needs a restart.
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<MaxioOptions>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = o.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10),               // per attempt; the service enforces a 30 s total
                Retry = new RetryOptions { MaxRetries = 2 },       // reads only; writes pass a retries-off RequestOptions
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() },
            };
            options.Server.Production.Us.Site = o.Subdomain!;
            options.Server.Production.Eu.Site = o.Subdomain!;
            if (!string.IsNullOrWhiteSpace(o.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = o.BaseUrl;
                options.Server.Production.Eu.BaseUrl = o.BaseUrl;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<StripedLocks>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }

    private sealed class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
    {
        public ValidateOptionsResult Validate(string? name, MaxioOptions options)
        {
            var error = MaxioOptions.Validate(options);
            return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
        }
    }
}
