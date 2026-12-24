using System;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioSettings
{
    public string ApiKey { get; set; } = null!;
    public string Subdomain { get; set; } = null!;
    public string ProductFamilyHandle { get; set; } = null!;
    public string? BaseUrl { get; set; }

    internal bool RequireSandbox { get; set; }
    internal string Site => Reference("site", Subdomain.ToLowerInvariant(), BaseUrl ?? "");

    // A compact, opaque, unambiguous reference, independent of email and provider IDs.
    internal static string Reference(string kind, params string[] parts) =>
        kind + "-" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)))[..32];
}

public static class MaxioConfiguration
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration, bool requireSandbox)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection("Maxio"))
            .PostConfigure(s =>
            {
                s.ApiKey ??= Environment.GetEnvironmentVariable("MAXIO_API_KEY")!;
                s.Subdomain ??= Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN")!;
                s.ProductFamilyHandle ??= Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY")!;
                s.RequireSandbox = requireSandbox;
            })
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => Regex.IsMatch(s.Subdomain ?? "", @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"),
                "Maxio:Subdomain must be a site label.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => string.IsNullOrEmpty(s.BaseUrl) || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)
                && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == ""), "Invalid Maxio:BaseUrl.")
            .ValidateOnStart();

        const string name = nameof(MaxioAdvancedBillingClient);
        services.AddHttpClient(name, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<MaxioSettings>>().Value);
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<MaxioSettings>();
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(4),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            if (string.IsNullOrEmpty(settings.BaseUrl)) options.Server.Production.Us.Site = settings.Subdomain;
            else options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(name), options);
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<PlanCatalog>();
        services.AddScoped<MaxioAccounts>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddHostedService<BillingRecovery>();
        return services;
    }
}
