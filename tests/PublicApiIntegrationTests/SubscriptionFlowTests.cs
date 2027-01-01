using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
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
    public async Task EnrollmentIsIsolatedAndDoesNotRepeatAfterAnUncertainOutcome()
    {
        var billing = new FakeBillingHandler();
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<MaxioClient>();
                services.AddScoped(_ => new MaxioClient(new HttpClient(billing, false), Options.Create(new MaxioOptions
                {
                    ApiKey = "test-key", BaseUrl = "https://billing.invalid/", ProductFamilyHandle = "family"
                })));
            });
        });
        var clientOptions = new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") };
        using var anonymous = app.CreateClient(clientOptions);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/subscription-plans")).StatusCode);
        using var shopper = app.CreateClient(clientOptions);
        using var other = app.CreateClient(clientOptions);
        await SignIn(shopper, "demouser@microsoft.com");
        await SignIn(other, "admin@microsoft.com");

        var plans = await shopper.GetFromJsonAsync<JsonElement[]>("/api/subscription-plans");
        Assert.AreEqual(2, plans!.Length);
        var body = new { productHandle = "pro", firstName = "Demo", lastName = "User" };
        var results = await Task.WhenAll(shopper.PostAsJsonAsync("/api/subscriptions", body), shopper.PostAsJsonAsync("/api/subscriptions", body));
        Assert.IsTrue(results.All(x => x.StatusCode == HttpStatusCode.OK));
        var first = await results[0].Content.ReadFromJsonAsync<JsonElement>();
        var second = await results[1].Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(first.GetProperty("id").GetInt64(), second.GetProperty("id").GetInt64());
        Assert.AreEqual(1, billing.SuccessfulCreates);
        var mine = await shopper.GetFromJsonAsync<JsonElement[]>("/api/my-subscriptions");
        var theirs = await other.GetFromJsonAsync<JsonElement[]>("/api/my-subscriptions");
        Assert.AreEqual(1, mine!.Length);
        Assert.AreEqual(0, theirs!.Length);

        var uncertain = new { productHandle = "uncertain", firstName = "Demo", lastName = "User" };
        Assert.AreEqual(HttpStatusCode.Accepted, (await shopper.PostAsJsonAsync("/api/subscriptions", uncertain)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await shopper.PostAsJsonAsync("/api/subscriptions", uncertain)).StatusCode);
        Assert.AreEqual(1, billing.UncertainCreates);
    }

    private static async Task SignIn(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = "Pass@word1" });
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(payload.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.GetProperty("token").GetString());
    }

    private sealed class FakeBillingHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, long> _customers = new();
        private readonly ConcurrentDictionary<string, (long Id, string Customer)> _subscriptions = new();
        public int SuccessfulCreates;
        public int UncertainCreates;

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(value) };
        private static object Subscription(long id, string reference) => new { id, state = "active", product_price_in_cents = 29900,
            current_period_ends_at = "2027-02-01T00:00:00Z", payment_collection_method = "remittance",
            customer = new { reference }, product = new { handle = "pro", name = "Pro" } };
        private static string Query(Uri uri) => Uri.UnescapeDataString(uri.Query.Split('=')[1]);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
            if (path.Contains("/products.json"))
            {
                if (request.RequestUri.Query.StartsWith("?page=2&", StringComparison.Ordinal)) return Json(Array.Empty<object>());
                return Json(new object[] { new { product = new { handle = "pro", name = "Pro", price_in_cents = 29900, interval = 1, interval_unit = "month", require_credit_card = false } },
                    new { product = new { handle = "uncertain", name = "Uncertain", price_in_cents = 100, interval = 1, interval_unit = "month", require_credit_card = false } } });
            }
            if (path == "/customers/lookup.json")
                return _customers.TryGetValue(Query(request.RequestUri), out var customerId) ? Json(new { customer = new { id = customerId } }) : Json(new { }, HttpStatusCode.NotFound);
            if (path == "/customers.json")
            {
                using var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var reference = data.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                var id = _customers.GetOrAdd(reference, _ => _customers.Count + 1);
                return Json(new { customer = new { id, reference } });
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                using var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var sub = data.RootElement.GetProperty("subscription");
                if (sub.GetProperty("product_handle").GetString() == "uncertain") { Interlocked.Increment(ref UncertainCreates); return Json(new { }, HttpStatusCode.InternalServerError); }
                Interlocked.Increment(ref SuccessfulCreates);
                var reference = sub.GetProperty("reference").GetString()!;
                var customer = sub.GetProperty("customer_reference").GetString()!;
                _subscriptions[reference] = (42, customer);
                return Json(new { subscription = Subscription(42, customer) });
            }
            if (path == "/subscriptions/lookup.json")
                return _subscriptions.TryGetValue(Query(request.RequestUri), out var sub) ? Json(new { subscription = Subscription(sub.Id, sub.Customer) }) : Json(new { }, HttpStatusCode.NotFound);
            // A failed read after a successful create must never release the enrollment claim.
            if (path == "/subscriptions/42.json") return Json(new { }, HttpStatusCode.UnprocessableEntity);
            if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var id = long.Parse(path.Split('/')[2]);
                var customer = _customers.FirstOrDefault(x => x.Value == id).Key;
                return Json(_subscriptions.Values.Where(x => x.Customer == customer).Select(x => new { subscription = Subscription(x.Id, x.Customer) }).ToArray());
            }
            return Json(new { }, HttpStatusCode.NotFound);
        }
    }
}
