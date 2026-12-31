using System;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.RateLimiting;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    // Maxio serves at most four concurrent API calls per site and queues or throttles the rest.
    private const int MaxConcurrentRequests = 4;
    private const int MaxQueuedRequests = 200;

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(o => o.HasUsableAddress, "A valid Maxio:Subdomain, or an absolute http(s) Maxio:BaseUrl, is required.");

        services.AddMemoryCache();
        services.AddScoped<IShopperAccountLookup, ShopperAccountLookup>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;

                // HTTP Basic with the API key as the user name; Maxio ignores the password.
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
                client.BaseAddress = options.GetBaseAddress();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                client.Timeout = Timeout.InfiniteTimeSpan; // The resilience pipeline owns timeouts.
            })
            .RedactLoggedHeaders(new[] { "Authorization" })
            .AddStandardResilienceHandler(options =>
            {
                // POSTs are retried too. That is safe because every create carries a unique reference, so
                // repeating one whose response was lost is refused by Maxio rather than duplicated.
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(90);
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
                options.RateLimiter.DefaultRateLimiterOptions = new ConcurrencyLimiterOptions
                {
                    PermitLimit = MaxConcurrentRequests,
                    QueueLimit = MaxQueuedRequests,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                };
            });

        return services;
    }
}
