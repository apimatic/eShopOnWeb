using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: refuse to start rather than discovering a missing secret on the first call.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or environment (Maxio__ApiKey).");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL.");
        if (settings.CallBudgetSeconds <= 0)
            throw new InvalidOperationException("Maxio:CallBudgetSeconds must be positive.");

        if (SubscriptionService.ParseCollectionMethod(settings.PaymentCollectionMethod) is null)
            throw new InvalidOperationException("Maxio:PaymentCollectionMethod must be one of remittance, invoice, automatic, prepaid.");

        services.AddSingleton(settings);

        // Options are built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            else
                options.Server.Production.Us.Site = settings.Subdomain!;
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded by CallBudgetSeconds
            // Logging: the DI registration supplies the host's ILoggerFactory (so MAXIO_ADVANCED_BILLING_LOG is
            // ignored); LogRequestBody stays at its default (off) — bodies carry personal data.
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Settle>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
