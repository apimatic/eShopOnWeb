using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SpinwheelApi;
using SpinwheelApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

public static class DebtManagerServiceExtensions
{
    /// <summary>
    /// Wires up the Spinwheel-backed debt manager: validates the Spinwheel settings at startup (the host
    /// refuses to boot without <c>Spinwheel:ApiKey</c>), registers the SDK client against the sandbox with
    /// the configured credential and optional base-URL overrides, and registers the debt-manager service.
    /// </summary>
    public static IServiceCollection AddDebtManager(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when Spinwheel:ApiKey is missing or blank.
        services.AddOptions<SpinwheelSettings>()
            .Bind(configuration.GetSection("Spinwheel"))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSpinwheelApiClient(options =>
            {
                // Credential comes from Spinwheel:ApiKey (loaded from SPINWHEEL_API_KEY into user-secrets);
                // never hard-coded, never read from the SDK's own fallback environment variable.
                options.BearerAuth = configuration["Spinwheel:ApiKey"];
                options.Environment = ServerEnvironment.Sandbox;

                // Per-attempt timeout for an interactive path; the whole /refresh budget is the 60 s poll loop.
                options.Timeout = TimeSpan.FromSeconds(20);

                // Optional overrides, used verbatim when set, in place of the sandbox addresses they stand for.
                var baseUrl = configuration["Spinwheel:BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Sandbox.BaseUrl = baseUrl;

                var secureBaseUrl = configuration["Spinwheel:SecureBaseUrl"];
                if (!string.IsNullOrWhiteSpace(secureBaseUrl))
                    options.Server.Secure.Sandbox.BaseUrl = secureBaseUrl;

                // LoggerFactory is filled from DI by the extension and request bodies are never logged
                // (LogRequestBody stays off), so account numbers, card expiry and billing addresses never reach a log.
            })
            // The SDK client is a singleton with an infinite handler lifetime, so recycle pooled connections
            // on a timer to pick up a DNS change over the app's weeks-long run.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<RefreshLockRegistry>();
        services.AddScoped<IDebtManagerService, DebtManagerService>();

        return services;
    }
}
