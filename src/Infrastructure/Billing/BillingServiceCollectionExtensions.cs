using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing backed by Maxio. Settings are validated on first use rather than at startup,
    /// so that a missing billing configuration does not take the catalog down with it.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddMemoryCache();

        services.AddTransient<TransientReadRetryHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;

                // Maxio uses the API key as the basic authentication user name; the password is a dummy.
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));

                client.BaseAddress = options.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .RedactLoggedHeaders(new[] { "Authorization" })
            .AddHttpMessageHandler<TransientReadRetryHandler>();

        services.AddScoped<ISubscriberDirectory, IdentitySubscriberDirectory>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
