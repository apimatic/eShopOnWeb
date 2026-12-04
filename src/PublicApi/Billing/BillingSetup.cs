using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingSetup
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // The host refuses to start when a Maxio setting is missing; the message names the key, never the value.
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(o => o.Validate() is null, "Maxio settings are invalid: check the Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment and Maxio:BaseUrl configuration keys.")
            .ValidateOnStart();

        services.AddTransient<MaxioErrorCaptureHandler>();
        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Built once, when the client is first resolved: a rotated key takes effect after a restart.
                var s = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
                var invalid = s.Validate();
                if (invalid is not null)
                {
                    throw new InvalidOperationException(invalid);
                }

                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15);   // per attempt; the whole call is bounded by MaxioGateway.Budget
                options.Retry = new RetryOptions { MaxRetries = 2 };

                var site = string.IsNullOrWhiteSpace(s.Subdomain) ? null : s.Subdomain;
                var baseUrl = string.IsNullOrWhiteSpace(s.BaseUrl) ? null : s.BaseUrl;
                if (s.UseEu)
                {
                    options.Environment = ServerEnvironment.Eu;
                    if (site is not null) options.Server.Production.Eu.Site = site;
                    if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
                }
                else
                {
                    options.Environment = ServerEnvironment.Us;
                    if (site is not null) options.Server.Production.Us.Site = site;
                    if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
                }
            })
            .AddHttpMessageHandler<MaxioErrorCaptureHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<ClaimStore>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<AdminPlanService>();
        return services;
    }
}
