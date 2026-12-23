using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Hosts the PublicApi with its Maxio settings pointed at a <see cref="FakeMaxioServer"/>. Nothing
/// here can reach the real Maxio: the Maxio HttpClient's transport is replaced by the fake, and
/// every <c>Maxio:*</c> setting (including any developer user-secrets) is overridden.
/// </summary>
public class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    public FakeMaxioServer Maxio { get; } = new();

    public Dictionary<string, string?> Settings { get; } = new()
    {
        ["Maxio:ApiKey"] = FakeMaxioServer.ApiKey,
        ["Maxio:Subdomain"] = "",
        ["Maxio:ProductFamilyHandle"] = FakeMaxioServer.ProductFamilyHandle,
        ["Maxio:BaseUrl"] = FakeMaxioServer.BaseUrl,
        ["Maxio:Environment"] = "",
        ["Maxio:PaymentCollectionMethod"] = "remittance",
        ["Maxio:PlanCacheSeconds"] = "0",
        ["Maxio:MaxReadRetries"] = "0"
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(Settings));

        builder.ConfigureTestServices(services =>
        {
            services.Configure<HttpClientFactoryOptions>(nameof(IBillingGateway), options =>
                options.HttpMessageHandlerBuilderActions.Add(handlerBuilder => handlerBuilder.PrimaryHandler = Maxio));
        });
    }

    /// <summary>
    /// Creates a client that already speaks https, so the API's HTTPS redirection never bounces a
    /// request - a followed redirect would silently drop the Authorization header.
    /// </summary>
    public HttpClient CreateHttpsClient()
    {
        return CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    public HttpClient CreateClientFor(string userName)
    {
        var client = CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName));
        return client;
    }
}
