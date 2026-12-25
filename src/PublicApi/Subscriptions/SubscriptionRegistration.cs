using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddHttpClient<MaxioClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers(); // No automatic logging of request URLs or authentication headers.
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        if (configuration.GetValue<bool>("UseOnlyInMemoryDatabase"))
            services.AddSingleton<IEnrollmentReservations, InMemoryEnrollmentReservations>();
        else
            services.AddScoped<IEnrollmentReservations, SqlEnrollmentReservations>();
    }
}
