using System;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Hosts the real PublicApi with its Maxio client pointed at a <see cref="FakeMaxio"/>. The Maxio
/// settings are overwritten after configuration binding, so these tests can never reach a real site,
/// whatever user-secrets or environment variables exist on the machine running them.
/// </summary>
public class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    public SubscriptionApiFactory()
    {
        // Call the in-memory server over https: the API redirects http when it knows an https port
        // (e.g. from ASPNETCORE_URLS), and the Authorization header does not survive a redirect.
        ClientOptions.BaseAddress = new Uri("https://localhost");
    }

    public FakeMaxio Maxio { get; } = new();

    /// <summary>Set to false to host the API as if the <c>Maxio</c> section had been left empty.</summary>
    public bool BillingConfigured { get; init; } = true;

    public HttpClient CreateClientFor(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = BillingConfigured ? FakeMaxio.ApiKey : null;
                options.ProductFamilyHandle = BillingConfigured ? FakeMaxio.ProductFamilyHandle : null;
                options.BaseUrl = BillingConfigured ? FakeMaxio.BaseUrl : null;
                options.Subdomain = null;
                options.Environment = null;
            });

            services.Configure<HttpClientFactoryOptions>(MaxioBillingGateway.HttpClientName,
                options => options.HttpMessageHandlerBuilderActions.Add(handlerBuilder => handlerBuilder.PrimaryHandler = Maxio));
        });
    }
}
