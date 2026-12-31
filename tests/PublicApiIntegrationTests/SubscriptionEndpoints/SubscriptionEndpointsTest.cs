using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    /// <summary>A minimal Maxio, so the whole stack below the endpoints runs without the network.</summary>
    private sealed class FakeMaxio : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<JsonNode> _subscriptions = new();
        private string? _customerReference;

        public bool Down { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            if (Down) return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            lock (_gate)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/products.json"))
                {
                    return Json("""
                        [{"product":{"handle":"test-plan","name":"Test plan","price_in_cents":1500,"interval":1,
                                     "interval_unit":"month","require_credit_card":false}}]
                        """);
                }

                if (path == "/customers/lookup.json")
                {
                    return _customerReference is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : Json(new JsonObject
                        {
                            ["customer"] = new JsonObject { ["id"] = 1, ["reference"] = _customerReference }
                        }.ToJsonString());
                }

                if (path == "/customers.json")
                {
                    _customerReference = JsonNode.Parse(body!)!["customer"]!["reference"]!.GetValue<string>();
                    return Json("""{"customer":{"id":1}}""", HttpStatusCode.Created);
                }

                if (path == "/customers/1/subscriptions.json")
                {
                    return Json(new JsonArray(_subscriptions.Select(s => s.DeepClone()).ToArray()).ToJsonString());
                }

                if (path == "/subscriptions.json")
                {
                    var reference = JsonNode.Parse(body!)!["subscription"]!["reference"]!.GetValue<string>();
                    var created = JsonNode.Parse("""
                        {"subscription":{"id":100,"state":"active",
                          "product_price_in_cents":1500,"currency":"USD","next_assessment_at":"2030-01-01T00:00:00+00:00",
                          "customer":{"id":1},"product":{"handle":"test-plan","name":"Test plan"}}}
                        """)!;
                    created["subscription"]!["reference"] = reference;
                    _subscriptions.Add(created);
                    return Json(created.ToJsonString(), HttpStatusCode.Created);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static HttpClient NewClient(FakeMaxio maxio, bool signedIn = true)
    {
        var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.ProductFamilyHandle = "test-family";
                    options.BaseUrl = "https://maxio.test/";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => maxio);
            }));

        // HTTPS from the start: a redirect would drop the Authorization header.
        var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        if (signedIn)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    private static async Task<JsonNode> ReadJson(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var client = NewClient(new FakeMaxio(), signedIn: false);
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "test-plan" });

        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = NewClient(new FakeMaxio());

        var plans = await ReadJson(await client.GetAsync("api/subscription-plans"));
        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-plan" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "test-plan" });
        var mine = await ReadJson(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(15m, plans["subscriptionPlans"]![0]!["price"]!.GetValue<decimal>());
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadJson(second))["alreadySubscribed"]!.GetValue<bool>());

        var subscription = (await ReadJson(first))["subscription"]!;
        Assert.AreEqual("active", subscription["state"]!.GetValue<string>());
        Assert.AreEqual(15m, subscription["price"]!.GetValue<decimal>());
        Assert.AreEqual(DateTimeOffset.Parse("2030-01-01T00:00:00+00:00"),
            subscription["nextBillingAt"]!.GetValue<DateTimeOffset>());
        Assert.AreEqual(1, mine["subscriptions"]!.AsArray().Count);
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{not json""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"no-such-plan"}""", HttpStatusCode.NotFound)]
    public async Task RejectsABadRequest(string body, HttpStatusCode expected)
    {
        var client = NewClient(new FakeMaxio());

        var response = await client.PostAsync("api/subscriptions",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task HidesUpstreamDetailsWhenMaxioIsDown()
    {
        var client = NewClient(new FakeMaxio { Down = true });

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("Maxio"), text);
    }
}
