using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody SDK client and the studio services. Refuses to start when any
    /// credential is missing or blank (no value is ever echoed).
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SectionName);
        var settings = section.Get<MindbodySettings>() ?? new MindbodySettings();

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them through user-secrets or the environment (Mindbody__ApiKey, ...) before starting.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Mindbody:BaseUrl is set but is not an absolute URL.");

        services.Configure<MindbodySettings>(section);

        // The SDK client is a singleton: options are captured once, so a rotated API key needs a restart.
        // Per attempt 10 s; the whole call is bounded by StudioService's own budget.
        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(10);
                options.Retry = new RetryOptions { MaxRetries = 2 }; // reads; every write passes MaxRetries = 0
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl!; // verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), // singleton client: keep DNS fresh
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<StaffTokenService>();
        services.AddSingleton<KeyedConverge>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioService>();
        return services;
    }
}
