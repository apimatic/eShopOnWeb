using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    /// <summary>
    /// Sandbox credentials arrive as environment variables; expose them under the <c>Maxio:</c> keys
    /// at the LOWEST precedence so user-secrets / appsettings / Maxio__* variables win. Values are never persisted.
    /// </summary>
    public static void AddMaxioEnvironmentFallback(this IConfigurationBuilder configuration)
    {
        var map = new System.Collections.Generic.Dictionary<string, string?>();
        void Add(string key, string variable)
        {
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) map[key] = value;
        }
        Add("Maxio:ApiKey", "MAXIO_API_KEY");
        Add("Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        Add("Maxio:Environment", "MAXIO_ENVIRONMENT");
        if (map.Count > 0) configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = map });
    }

    /// <summary>Binds <c>Maxio:*</c>, refuses to start when it is unusable, registers the client + billing service.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey variable.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or the Maxio__Subdomain variable.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");

        ServerEnvironment environment;
        if (string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
        else if (string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
        else throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        if (baseUrl != null && !Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(20);               // per attempt
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
            if (environment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddScoped<MaxioClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }

    /// <summary>Proves the key and site work before serving traffic.</summary>
    public static async Task VerifyMaxioAsync(this IServiceProvider provider, ILogger logger)
    {
        var client = provider.GetRequiredService<MaxioAdvancedBillingClient>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var site = await client.Sites.ReadSite(cancellationToken: cts.Token);
            logger.LogInformation("Maxio site reachable (test site: {Test})", site.Site.Test);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Maxio is not usable with the configured Maxio:* settings: " + ex.GetType().Name, ex);
        }
    }
}
