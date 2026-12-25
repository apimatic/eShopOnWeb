using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Builder;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingSetup
{
    internal const string Scheme = "SubscriptionBearer";
    internal const string Issuer = "eShopOnWeb.PublicApi";
    internal const string Audience = "eShopOnWeb.Subscriptions";

    public static SigningCredentials Configure(WebApplicationBuilder builder)
    {
        var config = builder.Configuration.GetSection("Maxio");
        var enabled = config.Exists();
        var development = builder.Environment.IsDevelopment();
        var secureKey = builder.Configuration["Authentication:PublicApiSigningKey"];
        var signingKey = secureKey == null && (!enabled || development)
            ? RandomNumberGenerator.GetBytes(32) : ParseSigningKey(secureKey);
        if (enabled)
        {
            var settings = config.Get<MaxioSettings>() ?? new MaxioSettings();
            if (string.IsNullOrWhiteSpace(settings.ApiKey)) throw InvalidSetting("ApiKey");
            if (Uri.CheckHostName(settings.Subdomain) != UriHostNameType.Dns || settings.Subdomain.Contains('.')
                || settings.Subdomain.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw InvalidSetting("Subdomain");
            if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle) || settings.ProductFamilyHandle.Length > 255
                || settings.ProductFamilyHandle.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
                throw InvalidSetting("ProductFamilyHandle");
            if (settings.BaseUrl != null && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var address)
                || (address.Scheme != "https" && !(development && address.IsLoopback && address.Scheme == "http"))
                || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0
                || settings.BaseUrl.Contains('{') || settings.BaseUrl.Contains('}')))
                throw InvalidSetting("BaseUrl");
            if (!development && builder.Configuration.GetValue<bool>("UseOnlyInMemoryDatabase"))
                throw new InvalidOperationException("Billing outside Development requires the existing SQL databases.");

            builder.Services.AddSingleton(settings);
            builder.Services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
                options.Server.Production.Us.Site = settings.Subdomain;
                if (settings.BaseUrl != null) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Timeout = TimeSpan.FromSeconds(3);
                options.Retry = new RetryOptions { MaxRetries = 1, IdempotentMethods = new[] { HttpMethod.Get } };
                options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false, UseCookies = false
            }).RemoveAllLoggers();
            builder.Services.AddScoped<MaxioGateway>();
            builder.Services.AddScoped<BillingClaimStore>();
            builder.Services.AddScoped<SubscriptionBilling>();
            builder.Services.AddHostedService<BillingReconciler>();
        }
        return new SigningCredentials(new SymmetricSecurityKey(signingKey), SecurityAlgorithms.HmacSha256Signature);
    }

    private static InvalidOperationException InvalidSetting(string name) => new($"Maxio:{name} is missing or invalid.");

    private static byte[] ParseSigningKey(string? value)
    {
        if (value != null)
        {
            var buffer = new byte[value.Length];
            if (Convert.TryFromBase64String(value, buffer, out int count) && count >= 32)
                return buffer.AsSpan(0, count).ToArray();
        }
        throw new InvalidOperationException("Authentication:PublicApiSigningKey must contain at least 32 random bytes, Base64-encoded.");
    }
}

internal sealed class BillingReconciler(IServiceScopeFactory scopes, IHostEnvironment environment,
    ILogger<BillingReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SubscriptionBilling>()
                    .ReconcileAsync(!environment.IsProduction(), deadline.Token);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Billing reconciliation pass deferred ({FailureKind}).", ex.GetType().Name);
            }
        }
    }
}
