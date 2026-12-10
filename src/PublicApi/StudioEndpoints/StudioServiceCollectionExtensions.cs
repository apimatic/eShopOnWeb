using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody client and the studio services. Refuses to start when a setting is missing.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey;
            // Per attempt; the whole request is bounded by the deadline StudioService puts on every call.
            options.Timeout = TimeSpan.FromSeconds(10);
            // Never log request bodies (they carry personal data and the staff password); set explicitly so the SDK's
            // environment variable cannot switch body logging on.
            options.Logging = options.Logging with { LogRequestBody = false };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
