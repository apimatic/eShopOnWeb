using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Debts;

/// <summary>
/// Wires the Spinwheel SDK client from the <c>Spinwheel:</c> configuration section.
/// </summary>
public static class SpinwheelRegistration
{
    public const string ApiKeyKey = "Spinwheel:ApiKey";
    public const string BaseUrlKey = "Spinwheel:BaseUrl";
    public const string SecureBaseUrlKey = "Spinwheel:SecureBaseUrl";

    private const string HttpClientName = "Spinwheel";

    public static IServiceCollection AddSpinwheelDebtManager(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan) // options.Timeout bounds each attempt
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client below lives for the whole process (weeks): recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var options = new global::SpinwheelApi.SpinwheelApiClientOptions
            {
                Environment = global::SpinwheelApi.Servers.ServerEnvironment.Sandbox,
                Timeout = SpinwheelGateway.PerAttemptTimeout,
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                // Read the key on every request so a rotated Spinwheel:ApiKey reaches the next call without a restart.
                BearerAuthProvider = _ => new ValueTask<string?>(NullIfBlank(configuration[ApiKeyKey])),
                Logging = new global::SpinwheelApi.Core.Configuration.LoggingOptions
                {
                    // Assigned explicitly so SPINWHEEL_API_LOG can never switch body logging on: bodies carry account numbers.
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };

            // Optional overrides, used verbatim in place of the sandbox address each one stands for.
            var baseUrl = NullIfBlank(configuration[BaseUrlKey]);
            if (baseUrl is not null) options.Server.Default.Sandbox.BaseUrl = baseUrl;
            var secureBaseUrl = NullIfBlank(configuration[SecureBaseUrlKey]);
            if (secureBaseUrl is not null) options.Server.Secure.Sandbox.BaseUrl = secureBaseUrl;

            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new global::SpinwheelApi.SpinwheelApiClient(httpClient, options);
        });

        services.AddSingleton<Converge>();
        services.AddScoped<SpinwheelGateway>();
        services.AddScoped<DebtManager>();
        return services;
    }

    /// <summary>
    /// Refuses to start the host when the Spinwheel settings are unusable, instead of failing a shopper's first call.
    /// Never echoes a value.
    /// </summary>
    public static void ValidateSpinwheelSettings(IConfiguration configuration)
    {
        if (NullIfBlank(configuration[ApiKeyKey]) is null)
        {
            throw new InvalidOperationException(
                $"{ApiKeyKey} is not configured. Set it via user-secrets, an environment variable (Spinwheel__ApiKey) or your secret store before starting the app.");
        }

        foreach (var key in new[] { BaseUrlKey, SecureBaseUrlKey })
        {
            var value = NullIfBlank(configuration[key]);
            if (value is not null && !Uri.TryCreate(value, UriKind.Absolute, out _))
            {
                throw new InvalidOperationException($"{key} is set but is not an absolute URL.");
            }
        }
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
