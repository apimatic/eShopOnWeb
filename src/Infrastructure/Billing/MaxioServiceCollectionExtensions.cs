using System;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Settings are checked on use rather than at startup, so the catalog keeps working without them.
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.CONFIG_NAME));

        var httpClient = services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>(client =>
        {
            // The resilience handler below is in charge of timeouts.
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        httpClient.RedactLoggedHeaders(new[] { "Authorization" });

        // Retries 408, 429 (honoring Retry-After), 5xx and network failures with exponential backoff. That is safe
        // for POST too: everything this integration creates carries a unique reference, so Maxio refuses a repeat.
        httpClient.AddStandardResilienceHandler(options =>
        {
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromSeconds(1);
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(45);
        });

        return services;
    }
}
