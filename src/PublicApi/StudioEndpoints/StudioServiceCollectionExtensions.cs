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

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Studio.Mindbody";

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // The host refuses to start when a credential is missing or blank.
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<MindbodySettings>>();
            var options = new MindbodyPublicApiClientOptions
            {
                // read on every request, so a rotated key needs no restart
                ApiKeyProvider = _ => ValueTask.FromResult<string?>(monitor.CurrentValue.ApiKey),
                Timeout = TimeSpan.FromSeconds(8), // per attempt; the total is bounded by MindbodyGateway
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };

            var baseUrl = monitor.CurrentValue.BaseUrl;
            if (!string.IsNullOrWhiteSpace(baseUrl))
            {
                options.Server.Default.Production.BaseUrl = baseUrl; // verbatim
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioCatalog>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        services.AddScoped<StudioQueryService>();
        return services;
    }
}

/// <summary>Fails startup naming each missing key (never a value).</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options) =>
        MindbodySettings.IsValid(options, out var error) ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
}
