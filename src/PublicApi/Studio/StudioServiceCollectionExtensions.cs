using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the studio integration. Settings come from the <c>Mindbody:</c> configuration section only; the
    /// host refuses to start when a required one is missing or blank.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SectionName);

        services.AddOptions<MindbodySettings>()
            .Bind(section)
            .Validate(s => Missing(s).Count == 0, "The Mindbody configuration is incomplete.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Mindbody:BaseUrl must be an absolute URL when it is set.")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        // The client is built once, when it is first resolved, from the configuration at that moment.
        services.AddMindbodyPublicApiClient(options =>
        {
            var settings = section.Get<MindbodySettings>() ?? new MindbodySettings();
            ThrowIfMissing(settings);

            options.ApiKey = settings.ApiKey;
            options.Timeout = TimeSpan.FromSeconds(8);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<SiteZoneCache>();
        services.AddScoped<MindbodyGateway>();
        services.AddScoped<SiteClock>();
        services.AddScoped<StudioCatalogService>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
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

    private static void ThrowIfMissing(MindbodySettings s)
    {
        var missing = Missing(s);
        if (missing.Count > 0)
            throw new InvalidOperationException("Missing Mindbody settings: " + string.Join(", ", missing) + ".");
    }

    private sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
    {
        public ValidateOptionsResult Validate(string? name, MindbodySettings options)
        {
            var missing = Missing(options);
            return missing.Count == 0
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail("Missing Mindbody settings: " + string.Join(", ", missing) + ".");
        }
    }
}
