using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

/// <summary>An in-memory stand-in for the Maxio HTTP API, behind the SDK's HttpClient seam.</summary>
internal sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    public int CustomerCreates, SubscriptionCreates, Migrations, Cancels;
    public bool DropNextSubscriptionCreate;        // provider acts, then the connection dies
    public readonly Dictionary<int, (string Handle, string State, int Customer)> Subs = new();
    private readonly Dictionary<string, int> _customers = new();
    private static readonly string[] Plans = ["eshop-pro", "basic-plan"];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        await Task.Yield();
        var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
        var path = req.RequestUri!.AbsolutePath;
        var query = req.RequestUri.Query;
        lock (_gate)
        {
            if (path.Contains("/products.json"))
                return Json(Plans.Select(h => new { product = new { handle = h, name = h, price_in_cents = h == "eshop-pro" ? 29900 : 2900, interval = 1, interval_unit = "month" } }));
            if (path.EndsWith("/customers/lookup.json"))
            {
                var reference = Uri.UnescapeDataString(Regex.Match(query, "reference=([^&]*)").Groups[1].Value);
                return _customers.TryGetValue(reference, out var cid) ? Json(new { customer = Cust(cid, reference) }) : Status(404);
            }
            if (path.EndsWith("/customers.json") && req.Method == HttpMethod.Post)
            {
                CustomerCreates++;
                var reference = JsonDocument.Parse(body).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                var cid = _customers.Count + 100;
                _customers[reference] = cid;
                return Json(new { customer = Cust(cid, reference) }, HttpStatusCode.Created);
            }
            if (path.EndsWith("/subscriptions.json") && req.Method == HttpMethod.Get)
            {
                var cid = int.Parse(Regex.Match(query, "customer_id=(\\d+)").Groups[1].Value);
                return Json(Subs.Where(s => s.Value.Customer == cid).Select(s => new { subscription = Sub(s.Key) }));
            }
            if (path.EndsWith("/subscriptions.json") && req.Method == HttpMethod.Post)
            {
                SubscriptionCreates++;
                var sub = JsonDocument.Parse(body).RootElement.GetProperty("subscription");
                var id = 1000 + Subs.Count;
                Subs[id] = (sub.GetProperty("product_handle").GetString()!, "active", sub.GetProperty("customer_id").GetInt32());
                if (DropNextSubscriptionCreate) { DropNextSubscriptionCreate = false; throw new HttpRequestException("connection reset"); }
                return Json(new { subscription = Sub(id) }, HttpStatusCode.Created);
            }
            var m = Regex.Match(path, "/subscriptions/(\\d+)(/migrations)?\\.json");
            if (m.Success)
            {
                var id = int.Parse(m.Groups[1].Value);
                if (!Subs.ContainsKey(id)) return Status(404);
                if (m.Groups[2].Success)
                {
                    Migrations++;
                    var handle = JsonDocument.Parse(body).RootElement.GetProperty("migration").GetProperty("product_handle").GetString()!;
                    Subs[id] = Subs[id] with { Handle = handle };
                    return Json(new { subscription = Sub(id) });
                }
                if (req.Method == HttpMethod.Get) return Json(new { subscription = Sub(id) });
                Cancels++;
                Subs[id] = Subs[id] with { State = "canceled" };
                return Json(new { subscription = Sub(id) });
            }
        }
        throw new InvalidOperationException($"Unexpected request {req.Method} {req.RequestUri}");
    }

    private static object Cust(int id, string reference) => new { id, reference, first_name = "a", last_name = "b", email = "a@b.c" };

    private object Sub(int id)
    {
        var s = Subs[id];
        return new
        {
            id, state = s.State, product_price_in_cents = s.Handle == "eshop-pro" ? 29900 : 2900,
            product = new { handle = s.Handle, name = s.Handle },
            customer = Cust(s.Customer, "x"),
            next_assessment_at = "2027-01-01T00:00:00Z",
        };
    }

    private static HttpResponseMessage Json(object o, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(int code) =>
        new((HttpStatusCode)code) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
}

public class MaxioSubscriptionServiceTests
{
    private static readonly Subscriber Alice = new("user-alice", "alice@example.com");
    private static readonly Subscriber Bob = new("user-bob", "bob@example.com");

    private static (MaxioSubscriptionService Svc, FakeMaxio Fake) Create()
    {
        var fake = new FakeMaxio();
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake),
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new MaxioSubscriptionService(client, new Settle(), settings, NullLogger<MaxioSubscriptionService>.Instance), fake);
    }

    [Fact]
    public async Task Subscribe_RejectsPlanNotListedForFamily()
    {
        var (svc, fake) = Create();
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.SubscribeAsync(Alice, "not-a-plan", default));
        Assert.Equal(400, ex.StatusCode);
        Assert.Equal(0, fake.SubscriptionCreates);
    }

    [Fact]
    public async Task Subscribe_ConcurrentDoubleClick_CreatesOneCustomerAndOneSubscription()
    {
        var (svc, fake) = Create();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => svc.SubscribeAsync(Alice, "eshop-pro", default)));
        Assert.Single(results.Select(r => r.Id).Distinct());
        Assert.All(results, r => Assert.Equal("active", r.State));
        Assert.Equal(1, fake.CustomerCreates);
        Assert.Equal(1, fake.SubscriptionCreates);
    }

    [Fact]
    public async Task Subscribe_DroppedConnectionAfterProviderActed_IsSettledAsSuccessWithoutSecondWrite()
    {
        var (svc, fake) = Create();
        fake.DropNextSubscriptionCreate = true;
        var sub = await svc.SubscribeAsync(Alice, "eshop-pro", default);
        Assert.Equal("eshop-pro", sub.PlanHandle);
        Assert.Equal(1, fake.SubscriptionCreates);
    }

    [Fact]
    public async Task SwitchThenCancel_ChangesPlanThenEndsSubscription_AndRepeatsAreSuccesses()
    {
        var (svc, fake) = Create();
        var sub = await svc.SubscribeAsync(Alice, "eshop-pro", default);

        var switched = await Task.WhenAll(svc.SwitchPlanAsync(Alice, sub.Id, "basic-plan", default),
                                          svc.SwitchPlanAsync(Alice, sub.Id, "basic-plan", default));
        Assert.All(switched, s => Assert.Equal("basic-plan", s.PlanHandle));
        Assert.Equal(1, fake.Migrations);

        var cancelled = await Task.WhenAll(svc.CancelAsync(Alice, sub.Id, default), svc.CancelAsync(Alice, sub.Id, default));
        Assert.All(cancelled, s => Assert.Equal("canceled", s.State));
        Assert.Equal(1, fake.Cancels);

        var again = await Assert.ThrowsAsync<SubscriptionException>(() => svc.SwitchPlanAsync(Alice, sub.Id, "eshop-pro", default));
        Assert.Equal(409, again.StatusCode);

        // a later subscribe is a new intent: carried out again
        var fresh = await svc.SubscribeAsync(Alice, "eshop-pro", default);
        Assert.NotEqual(sub.Id, fresh.Id);
        Assert.Equal(2, fake.SubscriptionCreates);
    }

    [Fact]
    public async Task SwitchAndCancel_OfAnotherUsersSubscription_AreNotFound()
    {
        var (svc, fake) = Create();
        var sub = await svc.SubscribeAsync(Alice, "eshop-pro", default);
        await svc.SubscribeAsync(Bob, "basic-plan", default);

        Assert.Equal(404, (await Assert.ThrowsAsync<SubscriptionException>(() => svc.SwitchPlanAsync(Bob, sub.Id, "basic-plan", default))).StatusCode);
        Assert.Equal(404, (await Assert.ThrowsAsync<SubscriptionException>(() => svc.CancelAsync(Bob, sub.Id, default))).StatusCode);
        Assert.Equal(0, fake.Migrations + fake.Cancels);
    }

    [Fact]
    public async Task ListMine_WithoutCustomer_IsEmptyAndCreatesNothing()
    {
        var (svc, fake) = Create();
        var list = await svc.ListMineAsync(Alice, default);
        Assert.Empty(list.Subscriptions);
        Assert.Equal(0, fake.CustomerCreates);
    }
}
