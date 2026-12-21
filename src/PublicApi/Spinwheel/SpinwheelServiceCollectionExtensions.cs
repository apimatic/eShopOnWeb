using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SpinwheelApi;
using SpinwheelApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Registers the Spinwheel-backed debt manager: the typed settings (with startup fail-fast on the
/// credential), the SDK client, the in-memory link/refresh store, and the debt service.
/// </summary>
public static class SpinwheelServiceCollectionExtensions
{
    public static IServiceCollection AddSpinwheelDebtManager(
        this IServiceCollection services, IConfiguration configuration)
    {
        // Bind Spinwheel:* and refuse to start when the API key is missing/blank, rather than
        // discovering it as an AuthSchemeException on the first call.
        services.AddOptions<SpinwheelSettings>()
            .Bind(configuration.GetSection(SpinwheelSettings.ConfigSection))
            .ValidateDataAnnotations()
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey),
                "Spinwheel:ApiKey is not configured. Set it via environment variable or user-secrets before starting the app.")
            .ValidateOnStart();

        // One clock for the SDK (retry/backoff) and the debt service (the 60s refresh budget);
        // tests can substitute a fake.
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<DebtLinkStore>();
        services.AddScoped<ISpinwheelDebtService, SpinwheelDebtService>();

        services.AddSpinwheelApiClient(options =>
            {
                var settings = configuration.GetSection(SpinwheelSettings.ConfigSection).Get<SpinwheelSettings>()
                               ?? new SpinwheelSettings();

                options.BearerAuth = settings.ApiKey;
                options.Environment = ServerEnvironment.Sandbox;

                // Per-attempt timeout; the whole refresh wait is bounded separately to 60s.
                options.Timeout = TimeSpan.FromSeconds(15);

                // Optional base-URL overrides — used verbatim in place of the sandbox defaults.
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!;
                }
                if (!string.IsNullOrWhiteSpace(settings.SecureBaseUrl))
                {
                    options.Server.Secure.Sandbox.BaseUrl = settings.SecureBaseUrl!;
                }

                // Sensitive data: card and bank account numbers travel in request bodies. Keep request
                // body logging off so a stray SPINWHEEL_API_LOG=trace can never write them to a log.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton with an infinite handler lifetime; recycle pooled
                // connections on a timer so a provider DNS change is picked up without a restart.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        return services;
    }
}
