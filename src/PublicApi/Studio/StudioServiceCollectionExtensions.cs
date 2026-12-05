using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody SDK client and the studio services. The <c>Mindbody:</c> settings are checked when the
    /// host starts, so a missing credential stops the app rather than failing the first booking.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Mindbody:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.SiteId) && int.TryParse(s.SiteId, out _), "Mindbody:SiteId is not configured or is not a number.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Username), "Mindbody:Username is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Password), "Mindbody:Password is not configured.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _), "Mindbody:BaseUrl is not an absolute URL.")
            .ValidateOnStart();

        // The options are read once, when the client is first resolved; a rotated key needs a restart.
        services.AddMindbodyPublicApiClient(options =>
            {
                var section = configuration.GetSection(MindbodySettings.SectionName);
                options.ApiKey = section["ApiKey"]; // config wins over the SDK's own environment variable
                var baseUrl = section["BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    options.Server.Default.Production.BaseUrl = baseUrl; // used verbatim
                }
                options.Timeout = TimeSpan.FromSeconds(8); // per attempt; the whole request is bounded by StudioGateway.RequestBudget
                options.Retry = new RetryOptions { MaxRetries = 1 }; // reads; every write passes StudioGateway.NoRetry
                // requests carry personal data and the staff password: never log bodies, and keep MINDBODY_PUBLIC_API_LOG inert
                options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
            })
            .AddHttpMessageHandler(() => new MindbodyWireDateHandler())
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioQueryService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}
