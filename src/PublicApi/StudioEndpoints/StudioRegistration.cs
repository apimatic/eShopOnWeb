using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioRegistration
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MindbodySettings>(configuration.GetSection(MindbodySettings.SECTION));

        // The options object is built once, when the client is first resolved; a rotated API key
        // needs a restart. The staff token is re-issued by MindbodyGateway without one.
        services.AddMindbodyPublicApiClient(options =>
        {
            var settings = MindbodySettings.Read(configuration);
            settings.Validate();
            options.ApiKey = settings.ApiKey;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            options.Timeout = TimeSpan.FromSeconds(8);   // per attempt; the whole request is bounded by StudioService.Budget
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(500), MaxJitter = TimeSpan.FromMilliseconds(100) };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }

    /// <summary>The host refuses to start when a setting is missing or blank.</summary>
    public static void ValidateStudioSettings(IConfiguration configuration) => MindbodySettings.Read(configuration).Validate();
}
