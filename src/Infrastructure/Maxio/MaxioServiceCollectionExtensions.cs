using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(options =>
        {
            options.ApiKey = configuration["Maxio:ApiKey"] ?? string.Empty;
            options.Subdomain = configuration["Maxio:Subdomain"] ?? string.Empty;
            options.ProductFamilyHandle = configuration["Maxio:ProductFamilyHandle"] ?? string.Empty;
            options.BaseUrl = configuration["Maxio:BaseUrl"];
        });
        services.AddSingleton<SubscriptionLockManager>();

        services.AddHttpClient<IMaxioApiClient, MaxioApiClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            options.Validate();

            client.BaseAddress = options.GetBaseUri();
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));

            var credentials = Convert.ToBase64String(
                Encoding.ASCII.GetBytes($"{options.ApiKey.Trim()}:x"));
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", credentials);
        });

        services.AddScoped<IMaxioBillingService, MaxioBillingService>();

        return services;
    }
}
