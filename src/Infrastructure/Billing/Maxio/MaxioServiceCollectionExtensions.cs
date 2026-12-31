using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public const string HttpClientName = "Maxio";

    /// <summary>
    /// Registers <see cref="ISubscriptionService"/> backed by Maxio Advanced Billing. Settings are validated on
    /// first use rather than at startup: missing billing settings must not take the rest of the API down.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddMemoryCache();
        services.AddSingleton<SubscribeLock>();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();

        services.AddHttpClient<MaxioClient>(HttpClientName)
            // Retries cover POSTs too: every write carries a unique reference, so a repeat cannot duplicate it.
            .AddStandardResilienceHandler(options =>
            {
                // Maxio serves at most 4 concurrent calls per site and asks clients not to exceed that.
                options.RateLimiter.DefaultRateLimiterOptions.PermitLimit = 4;
                options.RateLimiter.DefaultRateLimiterOptions.QueueLimit = 100;
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(20);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(60);
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
                options.Retry.MaxRetryAttempts = 2;
                options.Retry.Delay = TimeSpan.FromMilliseconds(500);
            });

        return services;
    }
}
