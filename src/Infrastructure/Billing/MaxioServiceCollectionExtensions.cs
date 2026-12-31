using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    public const string HttpClientName = "Maxio";

    // Maxio processes at most this many calls per site at a time and throttles sites that go beyond it.
    private const int MaxConcurrentCalls = 4;

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache();
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(HttpClientName, (serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                options.EnsureComplete();

                client.BaseAddress = options.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey!.Trim()}:x")));
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                MaxConnectionsPerServer = MaxConcurrentCalls,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            // The connection limit only holds if all clients share one handler; PooledConnectionLifetime covers DNS changes.
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            // The default loggers write request URLs, which contain user names.
            .RemoveAllLoggers();

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
