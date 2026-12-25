using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class BillingServices
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddHttpClient(MaxioClient.ClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers()
            .AddTypedClient<MaxioClient>();
        services.AddSingleton<InMemoryEnrollments>();
        services.AddScoped<EnrollmentGate>();
        services.AddScoped<ISubscriptionBilling, SubscriptionBilling>();
    }
}
