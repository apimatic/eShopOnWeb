using System;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }

    public static bool IsSiteLabel(string label) => label.Length is > 0 and <= 63
        && char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1])
        && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static bool IsBaseUrl(string? value) => value is null ||
        (value == value.Trim() && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback))
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0);
}

internal static class SubscriptionBillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration config, IHostEnvironment environment)
    {
        services.AddOptions<MaxioSettings>().Bind(config.GetSection("Maxio"))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is required.")
            .Validate(o => MaxioSettings.IsSiteLabel(o.Subdomain), "Maxio:Subdomain must be a site label.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(o => MaxioSettings.IsBaseUrl(o.BaseUrl), "Maxio:BaseUrl must be an absolute HTTPS URL or a loopback HTTP URL without credentials, query or fragment.")
            .ValidateOnStart();

        // ValidateOnStart checks the same section read when the singleton is created.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = config.GetSection("Maxio").Get<MaxioSettings>()!;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain;
            if (settings.BaseUrl is not null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = RetryOptions.Disabled();
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false, UseCookies = false
        })
        .RemoveAllLoggers();

        services.AddSingleton(new BillingSiteMode(environment.IsDevelopment() || environment.IsEnvironment("Testing")));
        services.AddScoped<MaxioBillingGateway>();
        services.AddScoped<SubscriptionBilling>();
        services.AddHostedService<BillingReconciler>();
    }
}

internal sealed record BillingSiteMode(bool RequireSandbox);
