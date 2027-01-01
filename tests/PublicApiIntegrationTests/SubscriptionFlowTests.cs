using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task LostSignupResponseIsReconciledWithoutCreatingAnotherSubscription()
    {
        var billing = new FakeBilling();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<MaxioClient>();
                services.AddScoped(_ => new MaxioClient(new HttpClient(billing, false), Options.Create(new MaxioOptions
                {
                    ApiKey = "test-key", BaseUrl = "http://localhost:1234", ProductFamilyHandle = "family"
                }), new MaxioGate()));
            }));
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/subscription-plans")).StatusCode);

        var login = await http.PostAsJsonAsync("/api/authenticate", new { username = "demouser@microsoft.com", password = "Pass@word1" });
        var token = (await JsonNode.ParseAsync(await login.Content.ReadAsStreamAsync()))!["token"]!.GetValue<string>();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var plans = await http.GetFromJsonAsync<JsonArray>("/api/subscription-plans");
        Assert.AreEqual("plan", plans![0]!["handle"]!.GetValue<string>());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/subscriptions", new { productHandle = "other" })).StatusCode);

        var first = await http.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        var second = await http.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var subscription = await second.Content.ReadFromJsonAsync<JsonObject>();
        Assert.AreEqual(42L, subscription!["id"]!.GetValue<long>());
        Assert.AreEqual("active", subscription["state"]!.GetValue<string>());
        Assert.AreEqual(1, billing.SubscriptionCreates);

        var mine = await http.GetFromJsonAsync<JsonArray>("/api/my-subscriptions");
        Assert.AreEqual(42L, mine![0]!["id"]!.GetValue<long>());
    }

    private sealed class FakeBilling : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        public int SubscriptionCreates { get; private set; }

        private JsonObject Subscription() => new()
        {
            ["id"] = 42, ["state"] = "active", ["product_price_in_cents"] = 2900,
            ["current_period_ends_at"] = "2027-02-01T00:00:00Z", ["payment_collection_method"] = "remittance",
            ["customer"] = new JsonObject { ["reference"] = _customerReference },
            ["product"] = new JsonObject { ["handle"] = "plan", ["name"] = "Plan", ["interval"] = 1, ["interval_unit"] = "month" }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json(new { site = new { id = 1, currency = "USD", relationship_invoicing_enabled = true } });
            if (path == "/products.json") return Json(new[] { new { product = new { handle = "plan", name = "Plan", price_in_cents = 2900, interval = 1, interval_unit = "month", product_family = new { handle = "family" } } } });
            if (path == "/customers/lookup.json") return _customerReference == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(new { customer = new { id = 10, reference = _customerReference } });
            if (path == "/customers.json")
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                _customerReference = body["customer"]!["reference"]!.GetValue<string>();
                return Json(new { customer = new { id = 10, reference = _customerReference } });
            }
            if (path == "/subscriptions/lookup.json")
                return _subscriptionReference == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(new JsonObject { ["subscription"] = Subscription() });
            if (path == "/subscriptions.json")
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                _subscriptionReference = body["subscription"]!["reference"]!.GetValue<string>();
                Assert.AreEqual("remittance", body["subscription"]!["payment_collection_method"]!.GetValue<string>());
                SubscriptionCreates++;
                throw new HttpRequestException("Simulated lost response after commit");
            }
            if (path == "/customers/10/subscriptions.json") return Json(new JsonArray(new JsonObject { ["subscription"] = Subscription() }));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
    }
}
