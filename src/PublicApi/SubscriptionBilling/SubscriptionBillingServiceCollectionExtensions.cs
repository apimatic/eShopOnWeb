using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public static class SubscriptionBillingServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey),
                $"{MaxioSettings.SectionName}:ApiKey is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.Subdomain) ||
                                  !string.IsNullOrWhiteSpace(settings.BaseUrl),
                $"{MaxioSettings.SectionName}:Subdomain or {MaxioSettings.SectionName}:BaseUrl is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle),
                $"{MaxioSettings.SectionName}:ProductFamilyHandle is required.");

        services.AddHttpClient<IMaxioApiClient, MaxioApiClient>((provider, client) =>
        {
            var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
            client.BaseAddress = settings.CreateBaseAddress();
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddMemoryCache();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
