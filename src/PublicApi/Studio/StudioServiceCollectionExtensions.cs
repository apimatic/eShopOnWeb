using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(s => s.Missing().Count == 0,
                "A Mindbody setting is missing or blank (Mindbody:ApiKey, :SiteId, :Username, :Password).")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.TryAddSingleton(TimeProvider.System);

        // Built once, when first resolved; a rotated secret takes effect on restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                Environment = ServerEnvironment.Production,
                Timeout = TimeSpan.FromSeconds(8), // per attempt; the request budget bounds the whole call
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                Retry = new RetryOptions { MaxRetries = 2 },
                // Never log request bodies (client details, the staff password); an explicit factory
                // also keeps MINDBODY_PUBLIC_API_LOG from arming body logging.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}
