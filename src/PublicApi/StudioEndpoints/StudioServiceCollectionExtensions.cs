using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody client and the studio services. The host refuses to start when a
    /// <c>Mindbody:</c> setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Configure(s =>
            {
                var read = MindbodySettings.Read(configuration);
                s.ApiKey = read.ApiKey; s.SiteId = read.SiteId; s.Username = read.Username; s.Password = read.Password; s.BaseUrl = read.BaseUrl;
            })
            .Validate(s => s.Validate() is null, "The Mindbody settings are incomplete: Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password are all required, and Mindbody:BaseUrl (optional) must be an absolute URI.")
            .ValidateOnStart();

        // One long-lived client. The settings are read live (not captured), so a rotated API key or login is
        // picked up without a restart; the base address is fixed when the client is first built.
        services.AddMindbodyPublicApiClient(options =>
            {
                var settings = MindbodySettings.Read(configuration);
                options.ApiKeyProvider = _ => new System.Threading.Tasks.ValueTask<string?>(MindbodySettings.Read(configuration).ApiKey);
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the request's own budget bounds the whole call
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}
