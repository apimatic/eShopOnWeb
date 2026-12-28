using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    private const string HttpClientName = "PayPalServerSdk.Payments";

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName))
            .Validate(s => s.Validate() is null, "PayPal settings are invalid.")
            .ValidateOnStart();

        // Fail fast with a message naming the missing key (never its value) before the host starts serving.
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        var problem = settings.Validate();
        if (problem is not null)
            throw new InvalidOperationException(problem + " Set it via environment/user-secrets (section 'PayPal').");

        // The SDK client is a long-lived singleton: it owns the OAuth token cache. Options are read once, here;
        // a rotated secret takes effect on restart.
        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)   // options.Timeout bounds each attempt
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! },
                Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds),
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions
                {
                    // Explicit factory + no body logging: card numbers travel in request bodies.
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();   // used verbatim, token request included
            return new PayPalServerSdkClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });

        services.AddSingleton<KeyedLock>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
