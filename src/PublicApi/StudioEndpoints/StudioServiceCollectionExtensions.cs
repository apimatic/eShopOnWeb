using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody SDK client (one long-lived instance), the gateway and the studio service.
    /// The host refuses to start when a required Mindbody setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .Validate(s => Missing(s).Count == 0,
                "Mindbody settings are not configured. Set Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and " +
                "Mindbody:Password (user-secrets in development, configuration elsewhere).")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Mindbody:BaseUrl must be an absolute URL when set.")
            .Validate(s => int.TryParse(s.SiteId, out _), "Mindbody:SiteId must be a number.")
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                // Runs once, when the client is first resolved: a rotated key needs a restart.
                var s = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = s.ApiKey;
                options.Environment = ServerEnvironment.Production;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Default.Production.BaseUrl = s.BaseUrl;
                // Per attempt. A call is bounded as a whole by MindbodyGateway.Budget.
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
                // Requests carry personal data (address, date of birth, phone): never log bodies.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }

    private static List<string> Missing(MindbodySettings s)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add("Mindbody:Password");
        return missing;
    }
}
