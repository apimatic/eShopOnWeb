using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Drives the real endpoints against a stubbed Maxio HTTP transport (no network).</summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private sealed class FakeMaxio : HttpMessageHandler
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public bool CustomerExists;
        public bool SubscriptionExists;
        public HttpStatusCode CreateSubscriptionStatus = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Enqueue($"{request.Method} {path}");
            HttpResponseMessage Json(HttpStatusCode s, string body) =>
                new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request };

            const string sub = """{"subscription":{"id":77,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2030-01-01T00:00:00Z","reference":"eshop:demouser@microsoft.com:eshop-pro","product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}""";

            if (request.Method == HttpMethod.Get && path.Contains("/product_families/"))
                return Task.FromResult(Json(HttpStatusCode.OK,
                    """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]"""));
            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
                return Task.FromResult(CustomerExists
                    ? Json(HttpStatusCode.OK, """{"customer":{"id":5,"reference":"x"}}""")
                    : Json(HttpStatusCode.NotFound, "{}"));
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                CustomerExists = true;
                return Task.FromResult(Json(HttpStatusCode.Created, """{"customer":{"id":5,"reference":"x"}}"""));
            }
            if (request.Method == HttpMethod.Get && path.Contains("/customers/5/subscriptions"))
                return Task.FromResult(Json(HttpStatusCode.OK, SubscriptionExists ? "[" + sub + "]" : "[]"));
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                if (CreateSubscriptionStatus == HttpStatusCode.OK)
                {
                    SubscriptionExists = true;
                    return Task.FromResult(Json(HttpStatusCode.Created, sub));
                }
                return Task.FromResult(Json(CreateSubscriptionStatus, """{"errors":["No payment method"]}"""));
            }
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }
    }

    private static (HttpClient Client, FakeMaxio Fake) NewClient()
    {
        var fake = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => fake)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return (client, fake);
    }

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var (client, _) = NewClient();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var (client, _) = NewClient();
        var doc = await client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        Assert.AreEqual("eshop-pro", doc.GetProperty("plans")[0].GetProperty("handle").GetString());
        Assert.IsFalse(doc.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribeIsIdempotent_OneCustomerOneSubscription()
    {
        var (client, fake) = NewClient();
        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(1, fake.Calls.Count(c => c.StartsWith("POST") && c.EndsWith("/customers.json")));
        Assert.AreEqual(1, fake.Calls.Count(c => c.StartsWith("POST") && c.EndsWith("/subscriptions.json")));

        var body = await first.Content.ReadFromJsonAsync<JsonElement>();
        var s = body.GetProperty("subscription");
        Assert.AreEqual("active", s.GetProperty("state").GetString());
        Assert.AreEqual(29900, s.GetProperty("priceInCents").GetInt64());
        Assert.IsTrue(s.TryGetProperty("nextBillingAt", out _));
    }

    [TestMethod]
    public async Task SubscribeRejectsPlanTheAppDoesNotOffer_WithoutWriting()
    {
        var (client, fake) = NewClient();
        var r = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "other" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task ProviderRefusalIsSurfacedAndClaimReleased()
    {
        var (client, fake) = NewClient();
        fake.CreateSubscriptionStatus = HttpStatusCode.UnprocessableEntity;
        var r = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);

        fake.CreateSubscriptionStatus = HttpStatusCode.OK;   // claim was released, so a retry goes through
        var retry = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptionsReturnsCallersSubscriptions()
    {
        var (client, _) = NewClient();
        await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        var doc = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(1, doc.GetProperty("subscriptions").GetArrayLength());
    }
}
