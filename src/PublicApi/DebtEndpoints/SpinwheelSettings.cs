using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SpinwheelApi;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// The <c>Spinwheel:</c> configuration section.
/// </summary>
public class SpinwheelSettings
{
    public const string CONFIG_NAME = "Spinwheel";

    public string? ApiKey { get; set; }

    /// <summary>Optional override for the Default server group, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional override for the Secure server group, used verbatim.</summary>
    public string? SecureBaseUrl { get; set; }
}

public static class SpinwheelServiceCollectionExtensions
{
    private const string HTTP_CLIENT_NAME = "Spinwheel.DebtManager";

    public static IServiceCollection AddSpinwheelDebts(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SpinwheelSettings>()
            .Bind(configuration.GetSection(SpinwheelSettings.CONFIG_NAME))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Spinwheel:ApiKey is not configured.")
            .Validate(s => IsOptionalAbsoluteUrl(s.BaseUrl), "Spinwheel:BaseUrl must be an absolute http(s) URL when set.")
            .Validate(s => IsOptionalAbsoluteUrl(s.SecureBaseUrl), "Spinwheel:SecureBaseUrl must be an absolute http(s) URL when set.")
            .ValidateOnStart();

        // The connection pool is recycled on a timer so a provider DNS change is picked up by the singleton client.
        services.AddHttpClient(HTTP_CLIENT_NAME, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<SpinwheelSettings>>();
            var settings = monitor.CurrentValue;
            var options = new SpinwheelApiClientOptions
            {
                // Asked on every request, so a rotated key is used without a restart when the source reloads.
                BearerAuthProvider = _ => new System.Threading.Tasks.ValueTask<string?>(monitor.CurrentValue.ApiKey),
                Timeout = TimeSpan.FromSeconds(10), // per attempt
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                Logging = new SpinwheelApi.Core.Configuration.LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), // explicit: SPINWHEEL_API_LOG is ignored
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;
            }
            if (!string.IsNullOrWhiteSpace(settings.SecureBaseUrl))
            {
                options.Server.Secure.Sandbox.BaseUrl = settings.SecureBaseUrl;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HTTP_CLIENT_NAME);
            return new SpinwheelApiClient(http, options);
        });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<SpinwheelDebtService>();
        return services;
    }

    private static bool IsOptionalAbsoluteUrl(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || (Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));
}

/// <summary>
/// Callers of one key take turns inside this process. Entries are removed once nobody holds or waits for them.
/// Nothing is stored that could outlive a request: the provider's record settles everything else.
/// </summary>
public sealed class KeyedLock
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    public async System.Threading.Tasks.Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries[key] = entry;
            }
            entry.Users++;
        }
        try
        {
            await entry.Gate.WaitAsync(ct);
        }
        catch
        {
            Release(key, entry, false);
            throw;
        }
        return new Releaser(() => Release(key, entry, true));
    }

    private void Release(string key, Entry entry, bool held)
    {
        if (held)
        {
            entry.Gate.Release();
        }
        lock (_entries)
        {
            if (--entry.Users == 0)
            {
                _entries.Remove(key);
            }
        }
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) release();
        }
    }
}
