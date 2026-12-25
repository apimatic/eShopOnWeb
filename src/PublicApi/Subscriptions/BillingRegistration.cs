using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class BillingRegistration
{
    internal const string HttpClientName = "MaxioBilling";

    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection("Maxio"))
            .Validate(x => !string.IsNullOrWhiteSpace(x.ApiKey), "Maxio:ApiKey is required.")
            .Validate(x => Regex.IsMatch(x.Subdomain, "^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\\z"), "Maxio:Subdomain must be a DNS label.")
            .Validate(x => !string.IsNullOrWhiteSpace(x.ProductFamilyHandle) && !x.ProductFamilyHandle.Contains(':') &&
                x.ProductFamilyHandle == x.ProductFamilyHandle.Trim(), "Maxio:ProductFamilyHandle must be a bare handle.")
            .Validate(x => MaxioSettings.ValidBaseUrl(x.BaseUrl), "Maxio:BaseUrl must be an absolute HTTPS URL (or a loopback HTTP URL).")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions();
            sp.GetRequiredService<IOptions<MaxioSettings>>().Value.Configure(options);
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });
        services.AddScoped<MaxioBilling>();
        services.AddScoped<SubscriptionEnrollment>();
        services.AddHostedService<BillingReconciliation>();
    }
}

internal sealed class BillingReconciliation(IServiceScopeFactory scopes, ILogger<BillingReconciliation> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<SubscriptionEnrollment>().ReconcileBatchAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogWarning("Billing reconciliation could not run ({FailureType})", ex.GetType().Name);
            }
        }
    }
}
