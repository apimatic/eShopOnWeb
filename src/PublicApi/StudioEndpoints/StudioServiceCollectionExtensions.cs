using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // The host refuses to start when a credential is missing or blank.
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(MindbodySettings.IsValid,
                "Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password must all be set " +
                "(user-secrets or environment), and Mindbody:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        // Our own registration wins over the extension's (TryAddSingleton), so its options can come from the
        // container. Built once at first resolve; the API key is a provider, so a rotated key needs no restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptionsMonitor<MindbodySettings>>();
            var options = new MindbodyPublicApiClientOptions
            {
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                ApiKeyProvider = _ => new System.Threading.Tasks.ValueTask<string?>(settings.CurrentValue.ApiKey),
                Timeout = TimeSpan.FromSeconds(8), // per attempt; a whole app request is bounded by MindbodyGateway.Budget
            };
            // Explicit factory (and no body logging): the MINDBODY_PUBLIC_API_LOG variable must not arm body logging.
            options.Logging = options.Logging with { LoggerFactory = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(), LogRequestBody = false };
            var baseUrl = settings.CurrentValue.BaseUrl;
            if (!string.IsNullOrWhiteSpace(baseUrl))
                options.Server.Default.Production.BaseUrl = baseUrl; // verbatim
            var http = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>().CreateClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });
        services.AddMindbodyPublicApiClient()
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioReads>();
        services.AddScoped<StudioBookings>();
        return services;
    }
}
