using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing with Maxio Advanced Billing. The host refuses to start when
    /// the "Maxio" section is incomplete.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey),
                "Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey environment variable.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is not configured.")
            .Validate(s => s.HasBaseUrl || !string.IsNullOrWhiteSpace(s.Subdomain),
                "Maxio:Subdomain is not configured. Set it, or set Maxio:BaseUrl.")
            .Validate(s => s.HasValidBaseUrl,
                "Maxio:BaseUrl must be an absolute http or https address.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                // Maxio takes the API key as the user name and a literal "x" as the password.
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };

                options.Environment = ServerEnvironment.Us;
                if (settings.HasBaseUrl)
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
                options.Server.Production.Us.Site = settings.Subdomain;

                // Per attempt. The total time of a request is bounded by the subscription service.
                options.Timeout = TimeSpan.FromSeconds(10);
                options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

                // Request bodies carry shoppers' names and email addresses.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a singleton, so recycle connections to pick up DNS changes.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<ISubscriptionBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionClaimStore, EfSubscriptionClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
