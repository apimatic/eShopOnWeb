using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services)
    {
        // Refuse to start with a missing or blank credential instead of failing on the first call.
        services.AddOptions<MaxioSettings>()
            .BindConfiguration(MaxioSettings.SECTION_NAME)
            .Validate(s => s.Validate() == null, "Maxio settings are invalid. Maxio:ApiKey and Maxio:Subdomain must be set; Maxio:Environment must be US or EU when set; Maxio:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        // Registered before the SDK extension so that this registration (which reads the bound settings) wins (TryAddSingleton).
        // The options are captured once, when the client is first resolved: a rotated key needs a restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var error = settings.Validate();
            if (error != null) throw new InvalidOperationException(error);

            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = settings.ResolveEnvironment(),
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 },
                Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                },
            };

            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Verbatim override, whichever environment is selected.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!.Trim();
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddMaxioAdvancedBillingClient(_ => { })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
