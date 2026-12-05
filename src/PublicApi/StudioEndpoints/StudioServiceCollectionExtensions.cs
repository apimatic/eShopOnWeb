using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the studio (Mindbody) integration. The host refuses to start when a required
    /// "Mindbody:" setting is missing; nothing is hard-coded.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MindbodySettings();
        configuration.GetSection(MindbodySettings.SectionName).Bind(settings);
        var problem = settings.Validate();
        if (problem is not null)
            throw new InvalidOperationException(problem);

        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(settings));
        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey;
            // One bound per attempt (6 s); a whole request is bounded by StudioHttp.Budget.
            options.Timeout = TimeSpan.FromSeconds(6);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            // Optional override, used verbatim as the base address.
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioCatalog>();
        services.AddScoped<StudioBookings>();
        return services;
    }
}
