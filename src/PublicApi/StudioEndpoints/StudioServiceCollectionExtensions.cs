using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    /// <summary>Per-attempt bound for one studio call; the request budget in <see cref="StudioRun"/> bounds the sum.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // the host refuses to start when a credential is missing or blank, rather than failing on the first shopper
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.CONFIG_NAME))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        // one long-lived HttpClient; options.Timeout is the per-attempt bound, so the HttpClient's own is infinite
        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), // the client is a singleton: keep DNS fresh over weeks
            });

        // The options are built once, when the client is first resolved: a rotated API key or
        // password takes effect on restart (the staff token itself is re-issued on a schedule).
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                Timeout = AttemptTimeout,
                // only reads are retried by the SDK (it never resends a POST on a 5xx or timeout, and
                // must not: the writes settle their own unknown outcomes)
                Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromSeconds(1), MaxJitter = TimeSpan.FromMilliseconds(250) },
                // set explicitly so MINDBODY_PUBLIC_API_LOG=trace can never switch request bodies
                // (address, birth date, phone, the staff password) into the logs
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false },
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioClaimStore>();
        services.AddScoped<StudioService>();
        return services;
    }
}
