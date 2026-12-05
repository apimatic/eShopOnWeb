using System;
using System.Net.Http;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Per-attempt SDK timeout; the whole call is bounded by <see cref="StudioService.Budget"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SECTION);

        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>().Bind(section).ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                // Read per request, so a rotated key in a reloadable source takes effect without a restart.
                options.ApiKeyProvider = _ => new ValueTask<string?>(section["ApiKey"]);
                options.Timeout = AttemptTimeout;
                // Only idempotent verbs are resent by the SDK (default); every write is a POST and is
                // reconciled by the application instead.
                options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(500) };

                var baseUrl = section["BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl; // verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteTimeService>();
        services.AddSingleton<StudioReferenceData>();
        services.AddScoped<StudioService>();
        return services;
    }
}
