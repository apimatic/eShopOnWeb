using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    /// <summary>
    /// Registers the studio integration. The <c>Mindbody:</c> settings are read and checked right here, so a host
    /// with a missing or blank value refuses to start. The SDK client is built once; a rotated secret takes effect
    /// when the process restarts.
    /// </summary>
    public static IServiceCollection AddStudioIntegration(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(TimeProvider.System);

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), // the client below lives as long as the process
            });

        services.AddSingleton(sp =>
        {
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                Timeout = TimeSpan.FromSeconds(8), // per attempt; the request's own budget bounds the whole call
                Retry = new RetryOptions { MaxRetries = 1 }, // reads only: every write call sets MaxRetries = 0
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    RedactedKeys = new[]
                    {
                        "sig", "signature", "access_token", "apikey", "api_key", "client_secret", "password",
                        "refresh_token", "code", "assertion", "client_assertion",
                        "AccessToken", "Authorization", "BirthDate", "MobilePhone",
                    },
                },
            };
            if (settings.BaseUrl != null)
            {
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            }

            return new MindbodyPublicApiClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<Converge>();
        services.AddSingleton<BookingIds>();
        services.AddSingleton<StudioService>();
        return services;
    }
}
