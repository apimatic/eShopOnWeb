using System.ComponentModel.DataAnnotations;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioSettings
{
    [Required(ErrorMessage = "Maxio:ApiKey is required.")]
    public string ApiKey { get; init; } = "";
    [Required(ErrorMessage = "Maxio:Subdomain is required.")]
    [RegularExpression(@"[a-zA-Z0-9][a-zA-Z0-9-]{0,62}", ErrorMessage = "Invalid Maxio:Subdomain.")]
    public string Subdomain { get; init; } = "";
    [Required(ErrorMessage = "Maxio:ProductFamilyHandle is required.")]
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }
}

public static class BillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new();
        Validator.ValidateObject(settings, new ValidationContext(settings), validateAllProperties: true);
        if (!string.IsNullOrEmpty(settings.BaseUrl) &&
            (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
             !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
             uri.UserInfo != "" || uri.Query != "" || uri.Fragment != ""))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS base address (HTTP allowed on loopback).");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            var server = options.Server.Production.Us;
            if (!string.IsNullOrEmpty(settings.BaseUrl))
                server.BaseUrl = settings.BaseUrl;
            else
                server.Site = settings.Subdomain;

            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = new() { MaxRetries = 1 };
            options.Logging = new() { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddSingleton<MaxioGateway>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<ISubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddHostedService<BillingReconciler>();
    }
}
