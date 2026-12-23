using System;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Hosts the real PublicApi with the Maxio HTTP transport replaced by <see cref="FakeMaxioApi"/>.
/// Everything above the transport - endpoints, service, gateway, client, retry handler - is real.
/// </summary>
public sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    public FakeMaxioApi Maxio { get; } = new();

    /// <summary>Adjusts the Maxio settings the application sees, after the defaults for the fake are applied.</summary>
    public Action<MaxioOptions>? ConfigureMaxio { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            // Replaces whatever the developer's own configuration (e.g. user-secrets) holds,
            // so these tests can never reach a real Maxio site.
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = FakeMaxioApi.ApiKey;
                options.BaseUrl = FakeMaxioApi.BaseUrl;
                options.Subdomain = null;
                options.Environment = null;
                options.ProductFamilyHandle = FakeMaxioApi.ProductFamilyHandle;
                options.DefaultPlanHandle = null;
                options.PaymentCollectionMethod = "remittance";
                options.TimeoutSeconds = 10;
                options.MaxRetries = 0;
                options.PlanCacheSeconds = 0;
                ConfigureMaxio?.Invoke(options);
            });

            services.AddHttpClient(MaxioClient.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio.CreateHandler());
        });
    }

    public HttpClient CreateAnonymousClient() => CreateClient(ProgramTest.ClientOptions);

    public HttpClient CreateClientFor(string token)
    {
        var client = CreateAnonymousClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
