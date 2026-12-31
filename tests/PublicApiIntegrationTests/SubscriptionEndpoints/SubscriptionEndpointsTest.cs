using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// The real endpoints, service and Maxio client, with only the Maxio server faked.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private sealed class FakeMaxio : HttpMessageHandler
    {
        private const string Product = """
            {"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month",
             "require_credit_card":false,"product_family":{"handle":"plans"}}
            """;

        private string? _customerReference;
        private string? _subscription;

        public bool Down { get; set; }
        public int SubscriptionsCreated { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down)
            {
                return Reply(HttpStatusCode.InternalServerError, "internal detail");
            }

            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json")) return Reply(HttpStatusCode.OK, $$"""[{"product":{{Product}}}]""");
            if (path.EndsWith("/products/handle/pro.json")) return Reply(HttpStatusCode.OK, $$"""{"product":{{Product}}}""");
            if (path.EndsWith("/customers/lookup.json"))
            {
                return _customerReference == null
                    ? Reply(HttpStatusCode.NotFound, "")
                    : Reply(HttpStatusCode.OK, $$$"""{"customer":{"id":5,"reference":"{{{_customerReference}}}"}}""");
            }
            if (path.EndsWith("/customers.json"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                return Reply(HttpStatusCode.Created, $$$"""{"customer":{"id":5,"reference":"{{{_customerReference}}}"}}""");
            }
            if (path.EndsWith("/customers/5/subscriptions.json"))
            {
                return Reply(HttpStatusCode.OK, _subscription == null ? "[]" : $"[{_subscription}]");
            }
            if (path.EndsWith("/subscriptions.json"))
            {
                SubscriptionsCreated++;
                _subscription = $$$"""
                    {"subscription":{"id":9,"state":"active","product_price_in_cents":29900,"currency":"USD",
                     "next_assessment_at":"2030-02-01T00:00:00Z","product":{{{Product}}}}}
                    """;
                return Reply(HttpStatusCode.Created, _subscription);
            }
            return Reply(HttpStatusCode.NotFound, "");
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private readonly FakeMaxio _maxio = new();

    private HttpClient Client(string? token, string apiKey = "test-key")
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Overrides anything in the developer's user secrets, so tests never reach a real site.
                services.PostConfigure<MaxioSettings>(settings =>
                {
                    settings.ApiKey = apiKey;
                    settings.ProductFamilyHandle = "plans";
                    settings.Subdomain = "unused";
                    settings.BaseUrl = "http://maxio.test";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));

        // An https base address avoids a redirect, which would drop the Authorization header.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = Client(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var plans = await Json(await client.GetAsync("api/subscription-plans"));
        Assert.AreEqual(299m, plans.GetProperty("plans")[0].GetProperty("price").GetDecimal());

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await Json(second)).GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(1, _maxio.SubscriptionsCreated);

        var mine = (await Json(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions")[0];
        Assert.AreEqual("pro", mine.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", mine.GetProperty("state").GetString());
        Assert.AreEqual(29900, mine.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual("2030-02-01T00:00:00+00:00", mine.GetProperty("nextBillingDate").GetString());
    }

    [DataTestMethod]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""not json""", HttpStatusCode.BadRequest)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task HidesUpstreamFaults()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        _maxio.Down = true;

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
    }

    [TestMethod]
    public async Task LeavesTheRestOfTheShopWorkingWithoutMaxio()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken(), apiKey: "");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }
}
