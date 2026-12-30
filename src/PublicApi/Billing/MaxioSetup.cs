using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

/// <summary>An answer the endpoint turns into a 4xx/5xx status with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    /// <summary>True when a write may have been carried out although we could not read the answer.</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int status, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }
}

/// <summary>
/// Remembers the body of the last non-2xx Maxio answer of the current call, so the reason can be handed to the caller
/// whichever typed error the SDK built from it.
/// </summary>
public sealed class ReasonCaptureHandler : DelegatingHandler
{
    public sealed class Holder
    {
        public string? Body;
    }

    private static readonly AsyncLocal<Holder?> Current = new();

    public static Holder Begin()
    {
        var holder = new Holder();
        Current.Value = holder;
        return holder;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode && Current.Value is { } holder)
        {
            try
            {
                await response.Content.LoadIntoBufferAsync();
                holder.Body = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (Exception)
            {
                // the reason is best effort; the status is what matters
            }
        }

        return response;
    }

    /// <summary>Turns a Maxio error body ({"errors":[..]} or {"errors":{"field":[..]}}) into one sentence.</summary>
    public static string? Describe(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var parts = new List<string>();
            Flatten(doc.RootElement, null, parts);
            if (parts.Count > 0)
            {
                return string.Join("; ", parts);
            }
        }
        catch (JsonException)
        {
        }

        var text = body.Trim();
        return text.Length > 300 ? text[..300] : text;
    }

    private static void Flatten(JsonElement element, string? name, List<string> parts)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                parts.Add(name == null ? element.GetString()! : $"{name}: {element.GetString()}");
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Flatten(item, name, parts);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var childName = property.Name == "errors" || property.Name == "error" ? name : property.Name;
                    Flatten(property.Value, childName, parts);
                }

                break;
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client (built once) and the billing services. Refuses to start when the settings are unusable.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it in user-secrets or the environment before starting.");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it in user-secrets or the environment before starting.");
        }

        var environment = ParseEnvironment(settings.Environment);
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();

        services.AddSingleton(settings);
        services.AddTransient<ReasonCaptureHandler>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = environment;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded by BillingBudget
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (baseUrl != null)
                {
                    options.Server.Production.Us.BaseUrl = baseUrl;
                    options.Server.Production.Eu.BaseUrl = baseUrl;
                }

                // request bodies carry customer data: never log them, and stop MAXIO_ADVANCED_BILLING_LOG from forcing it
                options.Logging = new LoggingOptions { LogRequestBody = false };
            })
            .AddHttpMessageHandler<ReasonCaptureHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<Turns>();
        services.AddSingleton<MaxioGateway>();
        services.AddScoped<BillingService>();
        return services;
    }

    private static ServerEnvironment ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("us", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Us;
        }

        if (value.Trim().Equals("eu", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");
    }
}

/// <summary>A fixed set of locks picked by the key's hash: two copies of one repeat write take turns.</summary>
public sealed class Turns
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Take<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }
}
