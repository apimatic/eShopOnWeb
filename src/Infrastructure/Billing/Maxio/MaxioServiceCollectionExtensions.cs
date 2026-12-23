using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing, configured from the
    /// <c>Maxio</c> configuration section.
    /// </summary>
    /// <remarks>
    /// Settings are validated when billing is first used rather than at startup, so a host without
    /// Maxio settings still starts and serves everything else; subscription endpoints then answer
    /// 503 until it is configured.
    /// </remarks>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection(MaxioOptions.SectionName));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<MaxioPlanCatalogCache>();
        services.TryAddSingleton<KeyedAsyncLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>(MaxioBillingGateway.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi");
                // Time limits are enforced per attempt and in total by the resilience pipeline below.
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .AddStandardResilienceHandler(options =>
            {
                // Retries (exponential backoff with jitter, honouring Retry-After) cover transient
                // faults: connection errors, timeouts, 408, 429 and 5xx. Only safe methods are
                // retried — a POST that timed out may still have been applied, and replaying it is
                // the job of the idempotent subscribe flow, not of the transport.
                options.Retry.ShouldHandle = args =>
                {
                    var method = args.Context.GetRequestMessage()?.Method;
                    var isSafe = method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options;
                    return ValueTask.FromResult(isSafe && HttpClientResiliencePredicates.IsTransient(args.Outcome));
                };
                options.Retry.MaxRetryAttempts = 2;
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(40);
                // Must be at least twice the attempt timeout.
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
            });

        return services;
    }
}
