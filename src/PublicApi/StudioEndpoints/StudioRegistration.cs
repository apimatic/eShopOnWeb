using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioRegistration
{
    public static IServiceCollection AddStudioBookings(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);

        // The SDK client is a singleton. Its options are read once, when it is first resolved; a rotated
        // API key therefore needs a restart. The staff token is separate and is renewed in-process.
        services.AddMindbodyPublicApiClient(options =>
        {
            var settings = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
            options.ApiKey = settings.ApiKey;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
            }

            options.Timeout = TimeSpan.FromSeconds(8);                   // per attempt; the 25 s budget is in StudioGateway
            options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
        })
        .AddHttpMessageHandler(() => new NoTokenHandler())
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),          // the app runs for weeks: follow DNS changes
        });

        services.AddSingleton<StudioGateway>();
        services.AddSingleton<StudioLedger>();
        services.AddSingleton<StudioService>();
        return services;
    }
}

/// <summary>
/// GetSites is answered with the API key alone (a staff token is refused), but the SDK insists on a
/// non-empty authorization header. This drops the placeholder before the request leaves.
/// </summary>
public sealed class NoTokenHandler : System.Net.Http.DelegatingHandler
{
    public const string Sentinel = "no-token";

    protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
        System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
    {
        if (request.Headers.TryGetValues("authorization", out var values) && System.Linq.Enumerable.FirstOrDefault(values) == Sentinel)
        {
            request.Headers.Remove("authorization");
        }

        return base.SendAsync(request, cancellationToken);
    }
}
