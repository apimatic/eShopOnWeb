using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Per-attempt bound for one HTTP attempt to Mindbody; the endpoint deadline bounds the whole call.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        // One long-lived SDK client. Its options object is built once, when first resolved:
        // the API key is read then. The staff token is not part of it (see StaffTokenProvider).
        services.AddMindbodyPublicApiClient(options =>
        {
            var settings = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
            options.ApiKey = settings.ApiKey;
            options.Timeout = AttemptTimeout;
            options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 2 };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioClock>();
        services.AddScoped<StudioClassService>();
        services.AddScoped<StudioSlotService>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        services.AddScoped<StudioCancelService>();
        services.AddScoped<StudioTrainerService>();
        return services;
    }
}
