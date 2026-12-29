using System;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionServiceCollectionExtensions
{
    /// <summary>Registers the Maxio client and the subscription service. Settings come from the "Maxio" section.</summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);

        services.AddOptions<MaxioSettings>().Bind(section).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                // Maxio's HTTP Basic: the API key is the username, the password is the literal "x".
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? string.Empty, Password = "x" };

                options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl; // verbatim override

                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the service enforces the total budget
                // Request bodies carry customer names/emails: never log them (LogRequestBody stays off).
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedLocks>();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}

internal sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var result = MaxioSettings.Validate(options);
        return result == ValidationResult.Success
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(result!.ErrorMessage!);
    }
}
