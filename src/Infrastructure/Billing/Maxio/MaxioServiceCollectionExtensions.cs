using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public const string HTTP_CLIENT_NAME = "Maxio";

    /// <summary>
    /// Adds subscription billing backed by Maxio Advanced Billing.
    /// </summary>
    /// <remarks>
    /// Missing settings do not prevent the application from starting, as the rest of the shop works without them;
    /// billing operations then fail with <see cref="BillingError.NotConfigured"/>.
    /// </remarks>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.CONFIG_NAME));
        services.AddMemoryCache();
        services.AddTransient<MaxioRetryHandler>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(HTTP_CLIENT_NAME, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // Maxio processes at most 4 concurrent calls per site and penalizes clients exceeding that.
                MaxConnectionsPerServer = 4,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                // Credentials must not follow a redirect to another address.
                AllowAutoRedirect = false
            })
            .AddHttpMessageHandler<MaxioRetryHandler>();

        return services;
    }

    private static void ConfigureClient(IServiceProvider services, HttpClient client)
    {
        var options = services.GetRequiredService<IOptions<MaxioOptions>>().Value;
        if (options.GetValidationError() is { } error)
        {
            services.GetRequiredService<ILogger<MaxioBillingGateway>>().LogError("Subscription billing is not configured: {Error}", error);
            throw new BillingException(BillingError.NotConfigured, "Subscription billing is not available.");
        }

        client.BaseAddress = options.GetBaseAddress();
        // Covers all attempts of a request; MaxioRetryHandler limits the individual ones.
        client.Timeout = TimeSpan.FromSeconds(75);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // Maxio expects the API key as the user name; the password is a placeholder.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
    }
}
