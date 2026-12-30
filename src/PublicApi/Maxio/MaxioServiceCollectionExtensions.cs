using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole-call budget lives in <see cref="MaxioBilling"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration); // throws at startup when misconfigured

        services.AddSingleton(settings);
        services.AddSingleton<MaxioAdvancedBillingClient>(sp =>
        {
            var httpClient = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Environment = settings.ParseEnvironment(),
                Timeout = AttemptTimeout,
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Optional override: used verbatim as the API base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            return new MaxioAdvancedBillingClient(httpClient, options);
        });
        services.AddSingleton<KeyedTurns>();
        services.AddScoped<MaxioBilling>();
        return services;
    }
}

/// <summary>A fixed set of locks picked by key hash; nothing is kept per key.</summary>
public sealed class KeyedTurns
{
    private readonly SemaphoreSlim[] _locks = CreateLocks();

    private static SemaphoreSlim[] CreateLocks()
    {
        var l = new SemaphoreSlim[64];
        for (var i = 0; i < l.Length; i++) l[i] = new SemaphoreSlim(1, 1);
        return l;
    }

    public async System.Threading.Tasks.Task<T> Take<T>(string key, Func<System.Threading.Tasks.Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }
}
