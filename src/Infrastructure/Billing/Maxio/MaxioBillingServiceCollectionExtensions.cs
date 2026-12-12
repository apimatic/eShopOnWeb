using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing, bound from
    /// the <c>Maxio</c> configuration section (<c>Maxio:ApiKey</c>, <c>Maxio:Subdomain</c>,
    /// <c>Maxio:ProductFamilyHandle</c>, optional <c>Maxio:BaseUrl</c>). The host refuses to start when
    /// a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The SDK client is a singleton whose options are built once, on first resolution (a rotated API
        // key therefore takes effect on restart). Settings are re-read from configuration here.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Explicit override: used verbatim instead of the subdomain-derived address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain?.Trim() ?? string.Empty;
                }

                // HTTP Basic: the API key is the username; the password is the literal "x".
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey?.Trim() ?? string.Empty, Password = "x" };

                // Per attempt. The whole call is bounded by the service's budgets.
                options.Timeout = settings.AttemptTimeout;

                // Request bodies carry personal data (email, names): never log them.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a long-lived singleton: recycle connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    /// <summary>Fails host start-up with every problem listed by key name — never a value.</summary>
    private sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
    {
        public ValidateOptionsResult Validate(string? name, MaxioSettings options)
        {
            var problems = options.Validate();
            return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
        }
    }
}
