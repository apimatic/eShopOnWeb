using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // The host refuses to start when a setting is missing or blank (no values are ever echoed).
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => s.Validate() is null, "Maxio settings are invalid. Set Maxio:ApiKey, Maxio:Subdomain and Maxio:Environment (US or EU).")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the client is first resolved: a rotated secret needs a restart.
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                var problem = settings.Validate();
                if (problem is not null) throw new InvalidOperationException(problem);

                MaxioSettings.TryParseEnvironment(settings.Environment, out var environment);
                options.Environment = environment;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole call is bounded in BillingService

                var production = options.Server.Production;
                production.Us.Site = settings.Subdomain!;
                production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim, instead of deriving the address from the subdomain.
                    production.Us.BaseUrl = settings.BaseUrl;
                    production.Eu.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<BillingService>();
        return services;
    }

    private sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
    {
        public ValidateOptionsResult Validate(string? name, MaxioSettings options)
        {
            var problem = options.Validate();
            return problem is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problem);
        }
    }
}
