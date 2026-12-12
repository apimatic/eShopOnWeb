using System;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. The host refuses to start when
    /// the <c>Maxio</c> settings are incomplete (see <see cref="MaxioSettings.Validate"/>).
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the singleton client is first resolved: a rotated key takes effect on restart.
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient forever; recycle connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<SubscriptionConverge>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        var problems = settings.Validate();
        if (problems.Count > 0)
        {
            // Startup validation normally stops the host first; this guards any other construction path.
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey!.Trim(),
            Password = "x", // Maxio: the API key is the user name and the password is the literal "x".
        };

        options.Environment = ServerEnvironment.Us;
        if (settings.HasBaseUrlOverride)
        {
            // Verbatim override; set on both regional members so it holds whichever environment is selected.
            var baseUrl = settings.BaseUrl!.Trim();
            options.Server.Production.Us.BaseUrl = baseUrl;
            options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            var site = settings.Subdomain!.Trim();
            options.Server.Production.Us.Site = site;
            options.Server.Production.Eu.Site = site;
        }

        // Per attempt. The whole-call budget is enforced by MaxioSubscriptionBillingService.
        options.Timeout = MaxioSubscriptionBillingService.PerAttemptTimeout;
        // Retry defaults kept on purpose: GETs retry, POSTs are never resent on 5xx/transport failure;
        // write recovery is owned by SubscriptionConverge. LogRequestBody stays off (customer PII in bodies).
    }

    private sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
    {
        public ValidateOptionsResult Validate(string? name, MaxioSettings options)
        {
            var problems = options.Validate();
            return problems.Count == 0
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(problems.Select(p => p + " Set it via user-secrets, environment variables or your secret store."));
        }
    }
}
