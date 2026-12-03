using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    private const string HTTP_CLIENT = "Mindbody";

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .ValidateOnStart();

        services.AddHttpClient(HTTP_CLIENT, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            // Options are built once, when the singleton client is first resolved. The API key is read
            // through a provider on every request, so a rotated key needs no restart.
            var settings = sp.GetRequiredService<IOptionsMonitor<MindbodySettings>>();
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKeyProvider = _ => new ValueTask<string?>(settings.CurrentValue.ApiKey),
                Timeout = TimeSpan.FromSeconds(8), // per attempt; endpoints own the whole-call budget
                Retry = new RetryOptions { MaxRetries = 2 }, // the SDK resends only idempotent verbs; every write here is a POST
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    // Bodies carry personal data and the staff password: never log them.
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(settings.CurrentValue.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.CurrentValue.BaseUrl!; // verbatim
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HTTP_CLIENT);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenService>();
        services.AddSingleton<SiteContext>();
        services.AddScoped<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
