using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one HTTP exchange with Maxio (the SDK default of 100 s is far too long).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Maxio queues more than 4 concurrent requests per site; we never send more than that from one process.</summary>
    public const int MaxConcurrentRequests = 4;

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing: settings bound from the <c>Maxio</c> section
    /// (validated when the host starts), the SDK client (one long-lived singleton), the gateway, the repeat
    /// convergence helper and the use-case service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart(); // refuse to start on missing credentials, not on the first request
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddSingleton<MaxioConcurrencyGate>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the client is first resolved; the singleton captures it, so a rotated key
                // takes effect on restart.
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient: recycle connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            .AddHttpMessageHandler(sp => new MaxioConcurrencyHandler(sp.GetRequiredService<MaxioConcurrencyGate>()));

        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioSiteProfile>();
        services.AddScoped<MaxioBillingGateway>();
        services.AddScoped<SubscriptionBillingService>();

        return services;
    }

    /// <summary>Applies settings to the SDK options. Public so tests can build a client the same way.</summary>
    public static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.Environment = ServerEnvironment.Us;
        if (settings.HasBaseUrlOverride)
        {
            // Verbatim override: used as the base address instead of the subdomain-derived host.
            // (The SDK itself drops a trailing '/' before appending the operation path.)
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        }

        // Maxio Basic auth: the API key is the username and the password is "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        options.Timeout = AttemptTimeout;
        options.Retry = new RetryOptions(); // defaults: GET/PUT/DELETE retried; POSTs only on 408/425/429/503

        // Customer create bodies carry personal data: never log request bodies. The DI helper assigns the host's
        // ILoggerFactory, which also disarms the MAXIO_ADVANCED_BILLING_LOG environment variable.
        options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
    }
}

/// <summary>Process-wide cap on concurrent Maxio requests (Maxio queues beyond 4 per site).</summary>
public sealed class MaxioConcurrencyGate
{
    public SemaphoreSlim Semaphore { get; } = new(MaxioBillingServiceCollectionExtensions.MaxConcurrentRequests,
        MaxioBillingServiceCollectionExtensions.MaxConcurrentRequests);
}

public sealed class MaxioConcurrencyHandler : DelegatingHandler
{
    private readonly MaxioConcurrencyGate _gate;

    public MaxioConcurrencyHandler(MaxioConcurrencyGate gate) => _gate = gate;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _gate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _gate.Semaphore.Release();
        }
    }
}
