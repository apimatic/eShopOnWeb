using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    // The host refuses to start without its Maxio settings; map them from the sandbox variables.
    private static WebApplicationFactory<Program> NewFactory()
    {
        MaxioTestSettings.MapFromSandboxEnvironment();
        return new WebApplicationFactory<Program>();
    }

    private static HttpClient Authorized(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        using var factory = NewFactory();
        var response = await factory.CreateClient().GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseShoppers()
    {
        using var factory = NewFactory();
        var client = Authorized(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());

        var plan = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, catalogBrandId = 1 });
        var date = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        var price = await client.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });

        Assert.AreEqual(HttpStatusCode.Forbidden, plan.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, price.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        using var factory = NewFactory();
        var client = Authorized(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=2026-13-45");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ABillingSystemThatCannotBeReachedIsAnsweredWith502()
    {
        // Fault injection at the SDK's HttpClient seam: the connection fails for every call.
        using var factory = NewFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<MaxioAdvancedBillingClient>();
            services.AddSingleton(_ => new MaxioAdvancedBillingClient(
                new HttpClient(new FailingHandler()),
                new MaxioAdvancedBillingClientOptions
                {
                    BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                    Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 0 }
                }));
        }));
        var client = Authorized(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetAsync("api/plans");
        var pause = await client.PostAsync("api/subscriptions/1/pause", null);

        Assert.AreEqual(HttpStatusCode.BadGateway, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, pause.StatusCode);
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection reset");
    }
}
