using System;
using System.Linq;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Total time one studio request may take, however many studio calls it makes (retries, waiting on a twin request).</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SECTION))
            .Validate(o => !MindbodyOptions.Validate(o).Any(),
                "The Mindbody settings are incomplete: Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password must all be set.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                // Read when the client is first resolved; a rotated ApiKey needs a restart.
                var o = configuration.GetSection(MindbodyOptions.SECTION).Get<MindbodyOptions>() ?? new MindbodyOptions();
                options.ApiKey = o.ApiKey;
                // Per attempt; the whole request is bounded by RequestBudget.
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 1 };
                // Request bodies carry personal data: never log them.
                options.Logging = options.Logging with { LogRequestBody = false };
                if (!string.IsNullOrWhiteSpace(o.BaseUrl))
                    options.Server.Default.Production.BaseUrl = o.BaseUrl!;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
