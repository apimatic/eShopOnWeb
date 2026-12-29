using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    private const string HTTP_CLIENT = "Maxio";

    /// <summary>
    /// Binds the "Maxio:" section, refuses to start when it is incomplete, and registers one long-lived SDK client.
    /// The secret is captured when the client is first resolved: rotation needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SECTION))
            .Validate(o => MaxioOptions.Validate(o) is null, "Maxio configuration is incomplete")
            .ValidateOnStart();

        // Fail fast with a message naming the missing KEYS (never values).
        var bound = configuration.GetSection(MaxioOptions.SECTION).Get<MaxioOptions>() ?? new MaxioOptions();
        if (MaxioOptions.Validate(bound) is { } problem)
            throw new InvalidOperationException("Maxio configuration invalid: " + problem);

        services.AddHttpClient(HTTP_CLIENT, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<MaxioOptions>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = o.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10),   // per attempt; the service enforces the whole-call budget
            };
            options.Server.Production.Us.Site = o.Subdomain ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(o.BaseUrl))
                options.Server.Production.Us.BaseUrl = o.BaseUrl!;
            // Explicit factory: the MAXIO_ADVANCED_BILLING_LOG env var can never force body logging on.
            options.Logging = options.Logging with { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false };
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HTTP_CLIENT), options);
        });
        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
