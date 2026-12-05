using System;
using System.Linq;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody SDK client and the studio services. The settings come from the "Mindbody" section
    /// (user-secrets, environment, ...); the host refuses to start when a required one is missing or blank.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                // Built once, when the client is first resolved: a rotated API key needs a restart.
                var settings = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = settings.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(8);           // per attempt; the request as a whole gets StudioService.Budget
                options.Retry = new RetryOptions { MaxRetries = 2 }; // only GET/DELETE/... are ever resent, never a POST
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioService>();
        return services;
    }

    private sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
    {
        public ValidateOptionsResult Validate(string? name, MindbodySettings options)
        {
            var missing = options.MissingKeys();
            return missing.Count == 0
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail($"Missing or blank studio settings: {string.Join(", ", missing)}.");
        }
    }
}
