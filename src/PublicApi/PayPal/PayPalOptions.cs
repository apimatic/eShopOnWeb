using System;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Bound from the "PayPal:" configuration section. Nothing here has a default value.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;

    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }
}

public sealed class PayPalOptionsValidator : IValidateOptions<PayPalOptions>
{
    public ValidateOptionsResult Validate(string? name, PayPalOptions o)
    {
        // Messages name the configuration key, never its value.
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) failures.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) failures.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(o.Environment)) failures.Add("PayPal:Environment is not configured.");
        else if (!o.Environment.Trim().Equals("sandbox", StringComparison.OrdinalIgnoreCase))
            failures.Add("PayPal:Environment must be 'sandbox': the SDK declares no other environment.");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3 || !o.Currency.Trim().All(char.IsLetter))
            failures.Add("PayPal:Currency must be a 3-letter ISO currency code.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            failures.Add("PayPal:BaseUrl must be an absolute URL when set.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public static class PayPalServiceCollectionExtensions
{
    public const string HttpClientName = "PayPalServerSdk";

    /// <summary>Per-attempt timeout; the whole-call budget is enforced in <see cref="PayPalGateway"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<PayPalOptions>, PayPalOptionsValidator>();
        services.AddOptions<PayPalOptions>()
            .Bind(configuration.GetSection(PayPalOptions.SectionName))
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // Built once, when first resolved: a rotated secret needs a process restart.
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<PayPalOptions>>().Value;
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = o.ClientId, ClientSecret = o.ClientSecret },
                Timeout = AttemptTimeout,
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                // LogRequestBody stays off (cards travel in request bodies). The factory is assigned
                // explicitly so PAY_PAL_SERVER_SDK_LOG=trace cannot switch body logging on.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };
            if (!string.IsNullOrWhiteSpace(o.BaseUrl))
            {
                // Used verbatim; the SDK builds the OAuth token request from the same server object.
                options.Server.Default.Sandbox.BaseUrl = o.BaseUrl.Trim();
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new PayPalServerSdkClient(http, options);
        });

        services.AddScoped<IPayPalGateway, PayPalGateway>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
