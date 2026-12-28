using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>A tiny in-memory stand-in for the Maxio endpoints the service uses.</summary>
internal sealed class FakeMaxio : HttpMessageHandler
{
    public List<string> Calls { get; } = new();
    private readonly object _gate = new();
    private int _nextSub = 100;
    private JsonObject? _customer;
    private readonly List<JsonObject> _subs = new();

    private static JsonObject Product(string handle, long cents) =>
        new() { ["product"] = new JsonObject { ["id"] = handle.GetHashCode() & 0xffff, ["handle"] = handle, ["name"] = handle, ["price_in_cents"] = cents, ["interval"] = 1, ["interval_unit"] = "month" } };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        lock (_gate)
        {
            Calls.Add($"{request.Method} {request.RequestUri.Host}{path}");
            JsonNode? result;
            if (path.EndsWith("/products.json"))
                result = new JsonArray(Product("pro", 29900), Product("basic", 2900));
            else if (path == "/customers/lookup.json")
            {
                if (_customer == null) return Json(HttpStatusCode.NotFound, new JsonObject());
                result = new JsonObject { ["customer"] = _customer.DeepClone() };
            }
            else if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                var c = JsonNode.Parse(body!)!["customer"]!.AsObject();
                _customer = new JsonObject { ["id"] = 7, ["reference"] = (string)c["reference"]!, ["email"] = (string)c["email"]! };
                result = new JsonObject { ["customer"] = _customer.DeepClone() };
            }
            else if (path == "/customers/7/subscriptions.json")
                result = new JsonArray(_subs.Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray());
            else if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var s = JsonNode.Parse(body!)!["subscription"]!.AsObject();
                var handle = (string)s["product_handle"]!;
                var sub = NewSub(_nextSub++, handle, (string)s["reference"]!);
                _subs.Add(sub);
                result = new JsonObject { ["subscription"] = sub.DeepClone() };
            }
            else if (path.StartsWith("/subscriptions/") && path.EndsWith("/migrations.json"))
            {
                var id = int.Parse(path.Split('/')[2]);
                var handle = (string)JsonNode.Parse(body!)!["migration"]!["product_handle"]!;
                var sub = _subs.Single(x => (int)x["id"]! == id);
                sub["product"] = Product(handle, handle == "pro" ? 29900 : 2900)["product"]!.DeepClone();
                result = new JsonObject { ["subscription"] = sub.DeepClone() };
            }
            else if (path.StartsWith("/subscriptions/") && request.Method == HttpMethod.Delete)
            {
                var id = int.Parse(path.Split('/')[2].Replace(".json", ""));
                var sub = _subs.Single(x => (int)x["id"]! == id);
                if ((string)sub["state"]! == "canceled") return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("already canceled") });
                sub["state"] = "canceled";
                result = new JsonObject { ["subscription"] = sub.DeepClone() };
            }
            else if (path.StartsWith("/subscriptions/") && request.Method == HttpMethod.Get)
            {
                var id = int.Parse(path.Split('/')[2].Replace(".json", ""));
                var sub = _subs.SingleOrDefault(x => (int)x["id"]! == id);
                if (sub == null) return Json(HttpStatusCode.NotFound, new JsonObject());
                result = new JsonObject { ["subscription"] = sub.DeepClone() };
            }
            else
                return Json(HttpStatusCode.NotFound, new JsonObject());
            return Json(HttpStatusCode.OK, result);
        }
    }

    public void AddForeignSubscription(int id)
    {
        lock (_gate)
        {
            var sub = NewSub(id, "pro", "someone-else");
            sub["customer"]!["reference"] = "other-user";
            _subs.Add(sub);
        }
    }

    private JsonObject NewSub(int id, string handle, string reference) => new()
    {
        ["id"] = id,
        ["state"] = "active",
        ["reference"] = reference,
        ["product_price_in_cents"] = handle == "pro" ? 29900 : 2900,
        ["next_assessment_at"] = "2027-02-01T00:00:00Z",
        ["product"] = Product(handle, handle == "pro" ? 29900 : 2900)["product"]!.DeepClone(),
        ["customer"] = new JsonObject { ["id"] = 7, ["reference"] = _customer?["reference"]?.DeepClone() ?? "demo" }
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private static (MaxioSubscriptionService Service, FakeMaxio Fake) Create()
    {
        var fake = new FakeMaxio();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" }
        };
        options.Server.Production.Us.BaseUrl = "http://maxio.test"; // verbatim override
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new MaxioSubscriptionService(client, settings, NullLogger<MaxioSubscriptionService>.Instance), fake);
    }

    [TestMethod]
    public async Task ListPlans_ReturnsFamilyPlans_UsingBaseUrlOverride()
    {
        var (svc, fake) = Create();
        var plans = await svc.ListPlansAsync(default);
        CollectionAssert.AreEquivalent(new[] { "pro", "basic" }, plans.Select(p => p.Handle).ToArray());
        Assert.IsTrue(fake.Calls.All(c => c.Contains("maxio.test")));
    }

    [TestMethod]
    public async Task Subscribe_ConcurrentRepeats_CreateOneCustomerAndOneSubscription()
    {
        var (svc, fake) = Create();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => svc.SubscribeAsync("demo", "d@x.test", "pro", default)));
        Assert.AreEqual(1, results.Select(r => r.SubscriptionId).Distinct().Count());
        Assert.AreEqual("pro", results[0].PlanHandle);
        Assert.AreEqual("active", results[0].State);
        Assert.AreEqual(1, fake.Calls.Count(c => c.StartsWith("POST") && c.EndsWith("/customers.json")));
        Assert.AreEqual(1, fake.Calls.Count(c => c.StartsWith("POST") && c.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_IsRejectedWithoutAnyWrite()
    {
        var (svc, fake) = Create();
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.SubscribeAsync("demo", "d@x.test", "nope", default));
        Assert.AreEqual(BillingFailure.InvalidRequest, ex.Failure);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task SwitchThenCancel_AreIdempotentAndEnforceOwnership()
    {
        var (svc, fake) = Create();
        var sub = await svc.SubscribeAsync("demo", "d@x.test", "pro", default);

        var switched = await svc.SwitchAsync("demo", sub.SubscriptionId, "basic", default);
        Assert.AreEqual("basic", switched.PlanHandle);
        var again = await svc.SwitchAsync("demo", sub.SubscriptionId, "basic", default);
        Assert.AreEqual("basic", again.PlanHandle);
        Assert.AreEqual(1, fake.Calls.Count(c => c.EndsWith("/migrations.json")));

        fake.AddForeignSubscription(900);
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.CancelAsync("demo", 900, default));
        Assert.AreEqual(BillingFailure.NotFound, ex.Failure);

        var c1 = await svc.CancelAsync("demo", sub.SubscriptionId, default);
        var c2 = await svc.CancelAsync("demo", sub.SubscriptionId, default);
        Assert.AreEqual("canceled", c1.State);
        Assert.AreEqual("canceled", c2.State);
        Assert.AreEqual(1, fake.Calls.Count(c => c.StartsWith("DELETE")));

        var mine = await svc.ListMineAsync("demo", default);
        Assert.AreEqual("canceled", mine.Single(s => s.SubscriptionId == sub.SubscriptionId).State);
    }

    [TestMethod]
    public async Task ListMine_WithoutCustomer_IsEmptyAndCreatesNothing()
    {
        var (svc, fake) = Create();
        Assert.AreEqual(0, (await svc.ListMineAsync("nobody", default)).Count);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("POST")));
    }
}
