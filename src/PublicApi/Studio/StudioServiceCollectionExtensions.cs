using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SectionName);

        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>().Bind(section).ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
        {
            // Built once when the client is first resolved; a rotated secret needs a restart.
            var settings = section.Get<MindbodySettings>() ?? new MindbodySettings();
            options.ApiKey = settings.ApiKey;
            options.Timeout = TimeSpan.FromSeconds(8); // per attempt; StudioGateway.Budget bounds the whole request
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim override
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            // The SDK client is a singleton: recycle pooled connections so DNS changes are honoured over weeks.
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioCatalog>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        services.AddScoped<StudioCancellationService>();
        return services;
    }
}
