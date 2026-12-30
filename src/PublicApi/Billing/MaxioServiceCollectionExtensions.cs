using System;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // The host refuses to start when a Maxio setting is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .Validate(s => s.Problems().Count == 0, "Maxio settings are incomplete")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // One client for the process; options are captured when it is first resolved (a rotated key needs a restart).
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = MaxioSettings.From(configuration);
                var problems = settings.Problems();
                if (problems.Count > 0) throw new InvalidOperationException(string.Join("; ", problems));

                options.Environment = settings.ServerEnvironment;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in MaxioBillingService

                var production = options.Server.Production;
                if (settings.ServerEnvironment == ServerEnvironment.Eu)
                {
                    production.Eu.Site = settings.Subdomain!.Trim();
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) production.Eu.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    production.Us.Site = settings.Subdomain!.Trim();
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) production.Us.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<SingleFlight>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }

    private sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
    {
        public ValidateOptionsResult Validate(string? name, MaxioSettings options)
        {
            var problems = options.Problems();
            return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems.ToList());
        }
    }
}
