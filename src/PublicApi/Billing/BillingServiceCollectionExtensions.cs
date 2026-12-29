using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.Hooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    private const string HttpClientName = "Maxio.AdvancedBilling";

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(MaxioSettings.SectionName).Bind(settings);
        settings.Validate(); // fail fast: the host refuses to start without credentials

        services.AddSingleton(Options.Create(settings));

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        // Built once when first resolved; a rotated key needs a restart.
        services.AddSingleton(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var logger = loggerFactory.CreateLogger("Maxio");
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(15), // per attempt; the whole-call budget lives in MaxioSubscriptionService
                // Explicit factory: the SDK's *_LOG environment switch (which can force request-body logging) stays off.
                Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false },
                // On every non-2xx answer, log the provider's own error body (error text only; requests carry no card data).
                Hooks = [SdkHook.OnResponse(async (res, ctx, ct) =>
                {
                    if (res.IsSuccessStatusCode || res.Content is null)
                    {
                        return;
                    }
                    await res.Content.LoadIntoBufferAsync();
                    var body = await res.Content.ReadAsStringAsync(ct);
                    logger.LogWarning("Maxio {Status} for {Method} {Path}: {Body}", (int)res.StatusCode, ctx.Method,
                        ctx.Uri.AbsolutePath, body.Length > 500 ? body[..500] : body);
                })],
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            }
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });

        services.AddSingleton<KeyedTurns>();
        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
