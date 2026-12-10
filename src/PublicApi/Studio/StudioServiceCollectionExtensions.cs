using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the studio features. The <c>Mindbody:</c> settings are checked here, so a host with a
    /// missing or blank one refuses to start instead of failing on the first booking.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.CONFIG_NAME);
        var settings = section.Get<MindbodySettings>() ?? new MindbodySettings();
        settings.Validate();
        services.Configure<MindbodySettings>(section);

        services.TryAddSingleton(TimeProvider.System);

        // The client is built once, on first use; a rotated key or base address needs a restart.
        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey; // set explicitly so the SDK's own environment fallback never masks a blank
            options.Timeout = TimeSpan.FromSeconds(8); // per attempt; each request is bounded as a whole by MindbodyGateway
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5), // the client is a singleton and the app runs for weeks: pick up DNS changes
        });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioSiteContext>();
        services.AddScoped<StudioService>();
        return services;
    }
}
