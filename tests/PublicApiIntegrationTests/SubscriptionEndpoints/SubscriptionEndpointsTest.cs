using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs the endpoints end to end with the Maxio HTTP API stubbed out, so no sandbox or credentials are needed.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient CreateClient(string? token)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioSettings>(settings =>
            {
                settings.ApiKey = "test-key";
                settings.BaseUrl = "http://maxio.test";
                settings.ProductFamilyHandle = "plans";
            });
            var stub = new MaxioStub();
            services.AddHttpClient<IBillingGateway, MaxioBillingGateway>().ConfigurePrimaryHttpMessageHandler(() => stub);
        }));

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task ReturnsNotAuthorizedWithoutToken(string path)
    {
        var response = await CreateClient(token: null).GetAsync(path);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsTheSubscription()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var mine = JsonDocument.Parse(await client.GetStringAsync("api/my-subscriptions")).RootElement.GetProperty("subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual(299m, mine[0].GetProperty("price").GetDecimal());
        Assert.AreEqual("active", mine[0].GetProperty("state").GetString());
        Assert.AreEqual("2027-01-31T00:00:00+00:00", mine[0].GetProperty("nextBillingDate").GetString());
    }

    [TestMethod]
    [DataRow("""{"planHandle":"missing"}""", HttpStatusCode.NotFound)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{", HttpStatusCode.BadRequest)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private const string Customer = """{"customer":{"id":3,"reference":"eshoponweb:demouser@microsoft.com"}}""";

        private const string Subscription = """
            {"subscription":{"id":7,"state":"active","product_price_in_cents":29900,"currency":"USD",
            "next_assessment_at":"2027-01-31T00:00:00+00:00","customer":{"id":3},
            "product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
            """;

        private bool _hasCustomer;
        private bool _hasSubscription;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string? body = null;

            if (path.EndsWith("/products.json"))
                body = """[{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""";
            else if (path == "/customers/lookup.json")
                body = _hasCustomer ? Customer : null;
            else if (path == "/customers.json" && (_hasCustomer = true))
                body = Customer;
            else if (path == "/customers/3/subscriptions.json")
                body = _hasSubscription ? $"[{Subscription}]" : "[]";
            else if (path == "/subscriptions.json" && (_hasSubscription = true))
                body = Subscription;

            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = Json(body) });
        }
    }
}
