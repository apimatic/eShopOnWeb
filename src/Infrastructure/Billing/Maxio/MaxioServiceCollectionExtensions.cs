using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio. Missing settings do not stop the host: the rest of
    /// the application works, and billing requests fail with <c>BillingNotConfiguredException</c>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));

        services.AddTransient<MaxioRetryHandler>(_ => new MaxioRetryHandler());
        services.AddHttpClient<MaxioClient>((provider, http) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                if (!settings.IsConfigured) return;

                http.BaseAddress = settings.ResolveBaseAddress();
                // BasicAuth scheme of the specification: the API key is the user name, the password is "x".
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:x")));
                http.Timeout = TimeSpan.FromSeconds(30);
            })
            .AddHttpMessageHandler<MaxioRetryHandler>()
            // The built-in loggers write full URIs, which contain the shopper's reference.
            .RemoveAllLoggers();

        services.AddSingleton<KeyedAsyncLock>();
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriberDirectory, IdentitySubscriberDirectory>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
