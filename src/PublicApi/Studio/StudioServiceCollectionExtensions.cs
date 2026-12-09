using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody SDK client and the studio services. The settings come from the
    /// <c>Mindbody:</c> section; the host refuses to start when a required one is missing or blank.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Mindbody:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.SiteId) && int.TryParse(s.SiteId, out _), "Mindbody:SiteId is not configured (it must be a number).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Username), "Mindbody:Username is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Password), "Mindbody:Password is not configured.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                var s = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = s.ApiKey;
                // The caller (a mobile app) works to a ~30s deadline: bound each attempt, keep retries few,
                // and let the studio service bound the whole request (see StudioService.Budget).
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // request bodies carry personal data and the staff password: never log them
                options.Logging = options.Logging with { LogRequestBody = false };
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Default.Production.BaseUrl = s.BaseUrl; // verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteFacts>();
        services.AddScoped<StudioService>();
        return services;
    }
}
