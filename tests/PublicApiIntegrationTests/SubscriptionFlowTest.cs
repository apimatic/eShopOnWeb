using System;
using System.Collections.Generic;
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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionFlowTest
{
    [TestMethod]
    public async Task ProtectsAccountsAndReconcilesConcurrentAndUncertainCreates()
    {
        var billing = new FakeMaxio();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(o => { o.ApiKey = "test-key"; o.BaseUrl = "https://billing.test"; o.ProductFamilyHandle = "family"; });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => billing);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var plans = await client.GetFromJsonAsync<SubscriptionPlan[]>("/api/subscription-plans");
        Assert.AreEqual(3, plans!.Length);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "outside" })).StatusCode);
        var creates = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "pro" })));
        Assert.IsTrue(creates.All(r => r.StatusCode == HttpStatusCode.OK));
        var first = await creates[0].Content.ReadFromJsonAsync<SubscriptionView>();
        var second = await creates[1].Content.ReadFromJsonAsync<SubscriptionView>();
        Assert.AreEqual(first!.Id, second!.Id);
        Assert.AreEqual(1, billing.SubscriptionCreates);
        Assert.AreEqual(1, billing.CustomerCreates);
        Assert.AreEqual("remittance", first.PaymentCollectionMethod);
        Assert.AreEqual(29900L, first.PriceInCents);

        // Maxio accepted the create but the response was lost; retry only performs lookup.
        var uncertain = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "uncertain" });
        Assert.AreEqual(HttpStatusCode.BadGateway, uncertain.StatusCode);
        var reconciled = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "uncertain" });
        Assert.AreEqual(HttpStatusCode.OK, reconciled.StatusCode);
        Assert.AreEqual(2, billing.SubscriptionCreates);
        var notRecorded = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "unresolved" });
        Assert.AreEqual(HttpStatusCode.BadGateway, notRecorded.StatusCode);
        var pending = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "unresolved" });
        Assert.AreEqual(HttpStatusCode.Accepted, pending.StatusCode);
        Assert.AreEqual(3, billing.SubscriptionCreates);
        var mine = await client.GetFromJsonAsync<SubscriptionView[]>("/api/my-subscriptions");
        Assert.AreEqual(2, mine!.Length);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await client.GetFromJsonAsync<SubscriptionView[]>("/api/my-subscriptions"))!.Length);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        private readonly Dictionary<string, long> _customers = new();
        private readonly Dictionary<string, (long Customer, object Body)> _subscriptions = new();
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            if (request.Method == HttpMethod.Get && path == "/site.json") return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
            if (request.Method == HttpMethod.Get && path == "/product_families/handle:family/products.json")
                return Json(new[] { Plan("pro"), Plan("uncertain"), Plan("unresolved") });
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
                return _customers.TryGetValue(query["reference"].ToString(), out var customer) ? Json(new { customer = new { id = customer } }) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var reference = doc.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                var id = ++CustomerCreates;
                _customers.Add(reference, id);
                return Json(new { customer = new { id } }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var s = doc.RootElement.GetProperty("subscription");
                var reference = s.GetProperty("reference").GetString()!;
                var handle = s.GetProperty("product_handle").GetString()!;
                var customer = s.GetProperty("customer_id").GetInt64();
                var id = ++SubscriptionCreates;
                Assert.AreEqual("remittance", s.GetProperty("payment_collection_method").GetString());
                if (handle == "unresolved") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var result = new { subscription = new { id, state = "active", product_price_in_cents = 29900, currency = "USD", current_period_ends_at = "2027-01-01T00:00:00Z", payment_collection_method = "remittance", product = new { handle, name = "Plan" } } };
                _subscriptions.Add(reference, (customer, result));
                return handle == "uncertain" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(result, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
                return _subscriptions.TryGetValue(query["reference"].ToString(), out var subscription) ? Json(subscription.Body) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var id = long.Parse(path.Split('/')[2]);
                return Json(_subscriptions.Values.Where(s => s.Customer == id).Select(s => s.Body).ToArray());
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static object Plan(string handle) => new { product = new { handle, name = "Plan", description = "", price_in_cents = 29900, interval = 1, interval_unit = "month", archived_at = (string?)null } };
        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(value) };
    }
}
