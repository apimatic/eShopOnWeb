using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }

    public bool ValidDestination() => string.IsNullOrEmpty(BaseUrl)
        ? Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z")
        : Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
          (uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp) &&
          uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";

    public MaxioAdvancedBillingClientOptions ClientOptions()
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = ApiKey, Password = "x" },
            Environment = ServerEnvironment.Us,
            Timeout = TimeSpan.FromSeconds(4),
            Retry = new RetryOptions { MaxRetries = 1 }
        };
        if (string.IsNullOrEmpty(BaseUrl))
            options.Server.Production.Us.Site = Subdomain;
        else
            options.Server.Production.Us.BaseUrl = BaseUrl;

        options.Logging = options.Logging with
        {
            LoggerFactory = NullLoggerFactory.Instance,
            LogRequestBody = false,
            RedactedKeys = [.. options.Logging.RedactedKeys, "first_name", "last_name", "email", "reference", "customer_id"]
        };
        return options;
    }
}

public static class BillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<BillingReferences>();
        services.AddSingleton<PlanCatalog>();
        services.AddSingleton<MaxioGateway>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<SubscriptionBilling>();
        services.AddScoped<ISubscriptionBilling>(sp => sp.GetRequiredService<SubscriptionBilling>());
        services.AddScoped<IBillingReconciler, BillingReconciler>();
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection("Maxio"))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => s.ValidDestination(), "Configure a valid Maxio:Subdomain or Maxio:BaseUrl.")
            .ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<MaxioSettings>>().Value);
        const string clientName = MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName;
        services.AddHttpClient(clientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(sp => new MaxioAdvancedBillingClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(clientName),
            sp.GetRequiredService<MaxioSettings>().ClientOptions()));
    }
}
