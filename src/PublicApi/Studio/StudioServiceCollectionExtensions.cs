using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody client and the studio services. Settings come from the <c>Mindbody:</c>
    /// section; the host refuses to start when a required one is missing or blank.
    /// </summary>
    public static IServiceCollection AddStudioBookings(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .Validate(o => Missing(o).Count == 0,
                "Mindbody settings are missing or blank: set the Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password settings.")
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                // The API key is read from configuration on every request, so a rotated key needs no restart.
                options.ApiKeyProvider = _ => new(configuration[$"{MindbodyOptions.SectionName}:ApiKey"]);
                options.Timeout = TimeSpan.FromSeconds(8);                  // per attempt; the 25 s request budget is the total
                options.Retry = new RetryOptions { MaxRetries = 1 };        // reads only: writes pass MaxRetries = 0 per call
                options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };

                var baseUrl = configuration[$"{MindbodyOptions.SectionName}:BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl;   // used verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteFacts>();
        services.AddSingleton<StudioQueryService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }

    internal static IReadOnlyList<string> Missing(MindbodyOptions o)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add(nameof(o.ApiKey));
        if (string.IsNullOrWhiteSpace(o.SiteId)) missing.Add(nameof(o.SiteId));
        if (string.IsNullOrWhiteSpace(o.Username)) missing.Add(nameof(o.Username));
        if (string.IsNullOrWhiteSpace(o.Password)) missing.Add(nameof(o.Password));
        return missing;
    }
}
