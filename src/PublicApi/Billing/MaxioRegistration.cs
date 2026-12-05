using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Read and validated now: the host refuses to start when a setting is missing.
        var settings = MaxioSettings.Load(configuration);

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                // The SDK's own environment-variable fallback is never used; the key comes from configuration only.
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15);
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Logging = options.Logging with { LogRequestBody = false };

                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Optional override, used verbatim as the API's base address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }

                options.Hooks =
                [
                    SdkHook.OnResponse((res, ctx) =>
                    {
                        if (res.IsSuccessStatusCode || ErrorCapture.Current.Value is not { } capture) return;
                        try
                        {
                            res.Content.LoadIntoBufferAsync().GetAwaiter().GetResult();
                            capture.Body = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        }
                        catch (Exception)
                        {
                            // the reason is a nicety; the status is still reported
                        }
                    }),
                ];
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<ClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}
