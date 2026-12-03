using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when a Mindbody setting is missing or blank.
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(MindbodySettings.IsValid,
                "Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password must be configured " +
                "(user-secrets or environment), and Mindbody:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
        {
            var settings = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();

            // Asked on every request, so a rotated API key applies without a restart.
            options.ApiKeyProvider = _ => new ValueTask<string?>(
                string.IsNullOrWhiteSpace(configuration[$"{MindbodySettings.SectionName}:ApiKey"])
                    ? null
                    : configuration[$"{MindbodySettings.SectionName}:ApiKey"]);

            // Per attempt; the request-wide budget is enforced by StudioService.
            options.Timeout = TimeSpan.FromSeconds(8);
            options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 2 };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            // The client is a long-lived singleton: recycle pooled connections so DNS changes are picked up.
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}
