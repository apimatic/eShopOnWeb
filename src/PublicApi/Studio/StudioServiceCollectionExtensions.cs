using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(MindbodySettings.IsValid,
                "Mindbody:ApiKey, Mindbody:SiteId (a number), Mindbody:Username and Mindbody:Password must be set and non-blank; " +
                "Mindbody:BaseUrl, when set, must be an absolute http(s) URL.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        // The SDK client is a long-lived singleton whose options are captured once, when it is first resolved.
        services.AddMindbodyPublicApiClient(options =>
        {
            var section = configuration.GetSection(MindbodySettings.SectionName);
            options.ApiKey = section["ApiKey"];

            var baseUrl = section["BaseUrl"];
            if (!string.IsNullOrWhiteSpace(baseUrl))
                options.Server.Default.Production.BaseUrl = baseUrl;

            // Per attempt; the endpoints add an overall budget through the request's cancellation token.
            options.Timeout = TimeSpan.FromSeconds(15);

            // Request bodies carry client PII: body/header logging stays at its default (off). Under this extension the logger
            // factory comes from the container, so the SDK's environment-driven log level is never armed.
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
