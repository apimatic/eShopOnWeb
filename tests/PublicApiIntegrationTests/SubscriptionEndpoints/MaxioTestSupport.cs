using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

public sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        var response = _responder(request);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }
}

public static class MaxioTestHost
{
    public static WebApplicationFactory<Program> Create(StubHttpMessageHandler handler)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                var dbSuffix = Guid.NewGuid().ToString("N");
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<CatalogContext>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.RemoveAll<AppIdentityDbContext>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("Catalog-" + dbSuffix));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("Identity-" + dbSuffix));
                services.RemoveAll<MaxioAdvancedBillingClient>();
                var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                var options = new MaxioAdvancedBillingClientOptions
                {
                    BasicAuth = new BasicAuthCredentials
                    {
                        Username = "test-placeholder",
                        Password = "x"
                    },
                    Environment = ServerEnvironment.Us,
                    Timeout = TimeSpan.FromSeconds(5),
                    Retry = RetryOptions.Disabled()
                };
                services.AddSingleton(new MaxioAdvancedBillingClient(httpClient, options));
            });
        });
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    public static HttpResponseMessage NotFound()
    {
        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(string.Empty, Encoding.UTF8, "application/json")
        };
    }
}
