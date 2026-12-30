using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    // Per-attempt bound. With 2 retries the worst case is 3 × 8 s + backoff (1 s + 2 s + jitter) ≈ 28 s,
    // inside the 30 s whole-call budget MaxioSubscriptionBillingService enforces with a CancellationToken.
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);
    private const int MaxRetries = 2;

    /// <summary>
    /// Registers Maxio subscription billing: settings bound from <c>Maxio:</c> and validated at start-up
    /// (the host refuses to start without them), the SDK client (one long-lived singleton), and the billing services.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The SDK builds its options once, when the client is first resolved, and keeps them for the
        // process lifetime: a rotated API key takes effect on restart.
        services.AddMaxioAdvancedBillingClient(options => ConfigureClient(options, configuration))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient; recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddScoped<ShopperIdentityResolver>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Validated at start-up; re-checked here so a host that skipped validation still never falls back to
        // the SDK's own environment variables or an unauthenticated client.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");

        // HTTP Basic: the API key is the username, the password is the literal "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey.Trim(), Password = "x" };

        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Explicit override, used verbatim as the API base address.
            options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain))
                throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
            options.Server.Production.Us.Site = settings.Subdomain.Trim();
        }

        options.Timeout = AttemptTimeout;
        options.Retry = new RetryOptions { MaxRetries = MaxRetries };

        // Customer requests carry PII (name, e-mail): never log bodies. The LoggerFactory is filled from the
        // container by AddMaxioAdvancedBillingClient, which also disarms the MAXIO_ADVANCED_BILLING_LOG switch.
        options.Logging = options.Logging with { LogRequestBody = false };
    }
}
