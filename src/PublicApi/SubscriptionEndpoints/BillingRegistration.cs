using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }
}

internal sealed record BillingConfiguration(MaxioSettings? Settings)
{
    public bool Enabled => Settings is not null;
}

internal static class BillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services)
    {
        services.AddSingleton(sp => Bind(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton(sp => sp.GetRequiredService<BillingConfiguration>().Settings ??
            throw new InvalidOperationException("Subscription billing is not configured."));
        services.AddScoped<SubscriptionBilling>();
        services.AddSingleton<MaxioGateway>();
        services.AddHostedService<BillingReconciliationWorker>();
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .AddHttpMessageHandler(() => new MaxioSingleSend.Handler())
            .RemoveAllLoggers();
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<MaxioSettings>();
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(4),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };
            if (settings.BaseUrl is { } baseUrl) options.Server.Production.Us.BaseUrl = baseUrl;
            else options.Server.Production.Us.Site = settings.Subdomain!;
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName), options);
        });
    }

    private static BillingConfiguration Bind(IConfiguration config, IHostEnvironment environment)
    {
        var settings = config.GetSection("Maxio").Get<MaxioSettings>();
        if (settings is null || settings is { ApiKey: null, Subdomain: null, ProductFamilyHandle: null, BaseUrl: null }) return new(null);

        if (string.IsNullOrWhiteSpace(settings.ApiKey)) throw Invalid("ApiKey");
        if (!MaxioGateway.ValidHandle(settings.ProductFamilyHandle)) throw Invalid("ProductFamilyHandle");
        if (settings.BaseUrl is { } address)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback && environment.IsDevelopment())) ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                address.Contains('{') || address.Contains('}') || address != address.Trim()) throw Invalid("BaseUrl");
        }
        else if (settings.Subdomain is not { } site || !Regex.IsMatch(site, "\\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\\z"))
        {
            throw Invalid("Subdomain");
        }

        if (environment.IsProduction() && config.GetValue<bool>("UseOnlyInMemoryDatabase"))
            throw new InvalidOperationException("Subscription billing requires durable storage in Production.");

        return new(settings);
    }

    private static InvalidOperationException Invalid(string key) => new($"Configure a valid Maxio:{key} value.");
}
