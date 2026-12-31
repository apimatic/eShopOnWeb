using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio as the billing gateway. The settings are validated on first use rather than at startup, so
    /// that a missing billing configuration doesn't take down the rest of the application.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache();
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.CONFIG_NAME));
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                MaxioSettings settings;
                try
                {
                    settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                }
                catch (OptionsValidationException ex)
                {
                    throw new BillingUnavailableException($"Maxio is not configured correctly. {ex.Message}", ex);
                }

                client.BaseAddress = settings.GetApiBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(15); // applies to each attempt
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                // Basic authentication with the API key as user name; the password is a fixed placeholder.
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
            })
            // The built-in loggers write full URLs, which contain the users' e-mail addresses.
            .RemoveAllLoggers();

        return services;
    }
}
