using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi;

public static class SubscriptionBillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(
            configuration.GetSection(MaxioOptions.SectionName));

        services.AddHttpClient<IMaxioBillingClient, MaxioBillingClient>((serviceProvider, client) =>
        {
            var options = serviceProvider
                .GetRequiredService<IOptions<MaxioOptions>>()
                .Value;

            options.Validate();

            client.BaseAddress = options.GetBaseUri();
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        });

        services.AddSingleton<UserSubscriptionLockProvider>();
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        return services;
    }
}
