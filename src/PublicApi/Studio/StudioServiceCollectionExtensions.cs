using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudioBookings(this IServiceCollection services, IConfiguration configuration)
    {
        // The host refuses to start when a Mindbody setting is missing or blank (names only are reported).
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(s => !MindbodySettings.Validate(s).Any(),
                "The Mindbody settings are incomplete (Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username, Mindbody:Password; optional Mindbody:BaseUrl).")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
        {
            // runs once, when the client is first resolved; the API key is asked again on every request
            // so a rotated key reaches the next call, and the base address is used verbatim when set
            options.Timeout = TimeSpan.FromSeconds(10);                     // per attempt; the request's total budget is StudioStore.Budget
            options.Retry = new RetryOptions { MaxRetries = 2 };            // reads only: the SDK never resends a POST on a timeout or 5xx
            options.ApiKeyProvider = _ => new ValueTask<string?>(configuration[$"{MindbodySettings.SectionName}:ApiKey"]);
            var baseUrl = configuration[$"{MindbodySettings.SectionName}:BaseUrl"];
            if (!string.IsNullOrWhiteSpace(baseUrl)) options.Server.Default.Production.BaseUrl = baseUrl;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioLookups>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioCatalogService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}
