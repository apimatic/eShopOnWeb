using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain) || !string.IsNullOrWhiteSpace(s.BaseUrl),
                "Maxio:Subdomain (or Maxio:BaseUrl) is not configured.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl)
                || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")),
                "Maxio:BaseUrl must be an absolute http(s) URL.")
            .Validate(s => MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod, out _),
                "Maxio:PaymentCollectionMethod is not a known collection method.")
            .Validate(s => s.AttemptTimeoutSeconds > 0 && s.CallBudgetSeconds > 0, "Maxio timeouts must be positive.")
            .ValidateOnStart();

        // The client is a singleton: this callback runs once, so a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
            options.Environment = ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(s.AttemptTimeoutSeconds > 0 ? s.AttemptTimeoutSeconds : 10);
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Production.Us.BaseUrl = s.BaseUrl!;   // verbatim override
            else
                options.Server.Production.Us.Site = s.Subdomain!;
            // no request-body logging: customer data is personal
            options.Logging = options.Logging with { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
