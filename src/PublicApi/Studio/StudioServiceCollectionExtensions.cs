using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the studio (Mindbody) feature. Throws at startup when the Mindbody settings are missing or invalid.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SECTION);
        var settings = section.Get<MindbodySettings>() ?? new MindbodySettings();
        settings.Validate();

        services.Configure<MindbodySettings>(section);

        services.AddMindbodyPublicApiClient(options =>
            {
                // Credentials come from configuration only; code sets them so the SDK environment variable never decides.
                options.ApiKey = settings.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(8);                 // per attempt; the 20 s request budget bounds the whole call
                options.Retry = new RetryOptions { MaxRetries = 2 };         // reads only: writes pass MaxRetries = 0 per call
                options.Logging = options.Logging with { LogRequestBody = false };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioScheduleService>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}
