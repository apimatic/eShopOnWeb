using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

        services.AddMindbodyPublicApiClient(options =>
            {
                var settings = section.Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = settings.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(8);   // per attempt; the whole-request bound lives in MindbodyGateway
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioReferenceData>();
        services.AddScoped<StudioClassService>();
        services.AddScoped<StudioSlotService>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        services.AddScoped<StudioTrainerService>();
        return services;
    }
}
