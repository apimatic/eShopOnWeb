using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio Advanced Billing as the subscription billing provider, configured from the
    /// <c>Maxio</c> configuration section.
    /// </summary>
    /// <remarks>
    /// Registration never fails on missing settings, so hosts that do not use subscriptions keep
    /// starting; an unconfigured integration reports itself as unavailable when it is called.
    /// </remarks>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services)
    {
        services.AddOptions<MaxioOptions>().BindConfiguration(MaxioOptions.SectionName);

        services.AddScoped<ISubscriberDirectory, IdentitySubscriberDirectory>();

        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>(MaxioBillingGateway.HttpClientName, ConfigureClient)
            .AddStandardResilienceHandler(ConfigureResilience);

        return services;
    }

    private static void ConfigureClient(IServiceProvider serviceProvider, HttpClient client)
    {
        var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
        if (options.GetConfigurationProblems().Count > 0)
        {
            // Left without an address or credentials; the gateway refuses to call out in this state.
            return;
        }

        client.BaseAddress = options.GetBaseAddress();

        // Maxio uses HTTP Basic authentication: the API key is the user name and the password is the
        // literal "x".
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey!.Trim()}:x"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi");
    }

    private static void ConfigureResilience(HttpStandardResilienceOptions resilience)
    {
        // Maxio processes at most 4 calls per site concurrently and throttles, then blocks with 429,
        // clients that pile on more. Queue the excess here instead of sending it.
        resilience.RateLimiter.DefaultRateLimiterOptions = new ConcurrencyLimiterOptions
        {
            PermitLimit = 4,
            QueueLimit = 100,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        };

        // Only reads are retried (transient network errors, 408, 429 and 5xx). A create whose
        // response was lost may still have succeeded, so repeating it is left to the caller, who
        // re-checks Maxio first.
        resilience.Retry.ShouldHandle = args =>
        {
            var method = args.Context.GetRequestMessage()?.Method;
            var isRead = method == HttpMethod.Get || method == HttpMethod.Head;
            return ValueTask.FromResult(isRead && HttpClientResiliencePredicates.IsTransient(args.Outcome));
        };
        resilience.Retry.MaxRetryAttempts = 2;
        resilience.Retry.Delay = TimeSpan.FromMilliseconds(500);
        resilience.Retry.BackoffType = DelayBackoffType.Exponential;
        resilience.Retry.UseJitter = true;

        resilience.AttemptTimeout.Timeout = TimeSpan.FromSeconds(20);
        resilience.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(50);

        // Must be at least twice the attempt timeout.
        resilience.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
    }
}
