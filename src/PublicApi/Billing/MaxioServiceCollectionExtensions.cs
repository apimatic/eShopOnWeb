using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one HTTP exchange with Maxio. The whole call is bounded by <see cref="SubscriptionService.RequestBudget"/>.</summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Maxio allows a limited number of concurrent requests per site; this process never exceeds it.</summary>
    internal const int MaxConcurrentMaxioRequests = 4;

    /// <summary>
    /// Registers the Maxio client, the billing gateway, the claim store and the subscription service.
    /// The host refuses to start when a required <c>Maxio:*</c> setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new MaxioConcurrencyLimiter(MaxConcurrentMaxioRequests));
        services.AddTransient<MaxioConcurrencyLimitHandler>();

        // The configure callback runs once, when the singleton client is first resolved; a rotated API key
        // therefore takes effect on the next process start.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            .AddHttpMessageHandler<MaxioConcurrencyLimitHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient: recycle connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<IMaxioBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            // Maxio Basic auth: the API key is the username, the password is the literal "x".
            Username = settings.ApiKey ?? string.Empty,
            Password = "x",
        };

        options.Environment = ServerEnvironment.Us;
        if (settings.HasBaseUrlOverride)
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        }

        options.Timeout = AttemptTimeout;

        // Customer create carries name and email: never log request bodies. LoggerFactory is filled from the
        // container by AddMaxioAdvancedBillingClient, which also disables the MAXIO_ADVANCED_BILLING_LOG switch.
        options.Logging = options.Logging with { LogRequestBody = false };
    }
}

/// <summary>Process-wide cap on concurrent Maxio requests.</summary>
public sealed class MaxioConcurrencyLimiter
{
    public MaxioConcurrencyLimiter(int maxConcurrency) => Semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);

    internal SemaphoreSlim Semaphore { get; }
}

/// <summary>Holds each outbound Maxio request until a concurrency slot is free (bounded by the call's token).</summary>
public sealed class MaxioConcurrencyLimitHandler : DelegatingHandler
{
    private readonly MaxioConcurrencyLimiter _limiter;

    public MaxioConcurrencyLimitHandler(MaxioConcurrencyLimiter limiter) => _limiter = limiter;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _limiter.Semaphore.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _limiter.Semaphore.Release();
        }
    }
}
