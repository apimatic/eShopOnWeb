using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio. Settings are validated on use rather than at startup, so a host
    /// without Maxio credentials still serves the rest of the application.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache();
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.CONFIG_NAME));
        services.AddTransient<MaxioRetryHandler>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        services.AddHttpClient<MaxioClient>((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                var errors = settings.GetValidationErrors();
                if (errors.Count > 0)
                {
                    throw new BillingUnavailableException($"Maxio is not configured. {string.Join(" ", errors)}");
                }

                client.BaseAddress = settings.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
                // Per the spec's BasicAuth scheme: the API key is the user name and the password is "x".
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            // The default loggers write full URLs, and lookup query strings contain user names.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioRetryHandler>();

        return services;
    }
}
