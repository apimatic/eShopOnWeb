using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    public static IServiceCollection AddStudio(this IServiceCollection services)
    {
        // The host refuses to start without every credential, rather than failing on the first studio call.
        services.AddOptions<MindbodySettings>()
            .BindConfiguration(MindbodySettings.SectionName)
            .Validate(MindbodySettings.IsValid,
                "Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password must be set, and Mindbody:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingletonTimeProvider();
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                Timeout = TimeSpan.FromSeconds(8),      // per attempt; the whole request is bounded by StudioGateway.Budget
                Retry = new RetryOptions { MaxRetries = 1 },
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
            };
            // Request bodies carry personal data: never log them, and never let MINDBODY_PUBLIC_API_LOG turn that on.
            options.Logging = new LoggingOptions
            {
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;   // verbatim
            return new MindbodyPublicApiClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });

        services.AddSingleton<StudioGateway>();
        services.AddSingleton<StudioCatalog>();
        services.AddScoped<StudioBookingService>();
        return services;
    }

    private static void TryAddSingletonTimeProvider(this IServiceCollection services) =>
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<TimeProvider>(services, TimeProvider.System);
}
