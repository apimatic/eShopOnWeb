using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.Billing.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    private const string HttpClientName = "MaxioBilling";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => MaxioSettings.IsValid(s, out _), "The Maxio: configuration section is incomplete (Maxio:ApiKey, Maxio:Subdomain or Maxio:BaseUrl, Maxio:Environment).")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName)
            .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // Built once, when first resolved: a rotated key needs a restart.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            if (!MaxioSettings.IsValid(s, out var error)) throw new InvalidOperationException(error);

            var options = new MaxioAdvancedBillingClientOptions
            {
                // Maxio takes the API key as the user name and the literal "x" as the password.
                BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!.Trim(), Password = "x" },
                Environment = s.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 },
                TimeProvider = TimeProvider.System,
            };
            options.Logging = options.Logging with { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false };

            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
            {
                var url = s.BaseUrl.Trim();
                if (s.IsEu) options.Server.Production.Eu.BaseUrl = url; else options.Server.Production.Us.BaseUrl = url;
            }
            else if (s.IsEu) options.Server.Production.Eu.Site = s.Subdomain!.Trim();
            else options.Server.Production.Us.Site = s.Subdomain!.Trim();

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<ClaimStore>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<AdminBillingService>();
        return services;
    }
}
