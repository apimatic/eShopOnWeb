using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox (credentials from the MAXIO_* environment variables). No stubs.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private const string Shopper = "demouser@microsoft.com";
    private static readonly string Run = Guid.NewGuid().ToString("N")[..6];

    private static HttpClient As(string? token)
    {
        var c = ProgramTest.NewClient;
        if (token != null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient ShopperClient() => As(ApiTokenHelper.GetUserToken(Shopper));
    private static HttpClient AdminClient() => As(ApiTokenHelper.GetAdminUserToken());

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpClient c, HttpMethod m, string url, object? body = null)
    {
        var req = new HttpRequestMessage(m, url);
        if (body != null) req.Content = JsonContent.Create(body);
        var res = await c.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        Console.WriteLine($"{m} {url} -> {(int)res.StatusCode} {text}");
        JsonElement el = default;
        if (!string.IsNullOrWhiteSpace(text)) { try { el = JsonDocument.Parse(text).RootElement.Clone(); } catch { } }
        return (res.StatusCode, el);
    }

    private static async Task<JsonElement> Ok(HttpClient c, HttpMethod m, string url, object? body = null)
    {
        var (s, b) = await Send(c, m, url, body);
        Assert.IsTrue((int)s is >= 200 and < 300, $"{m} {url} answered {(int)s}: {b}");
        return b;
    }

    private static async Task<(string Handle, int Id)> NewPlan(string label, decimal price)
    {
        var b = await Ok(AdminClient(), HttpMethod.Post, "api/admin/plans", new { name = $"Test {label} {Run}", monthlyPrice = price, brandId = 1 });
        return (b.GetProperty("handle").GetString()!, b.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task AuthIsEnforced()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(As(null), HttpMethod.Get, "api/plans")).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(As(null), HttpMethod.Post, "api/admin/plans", new { })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(ShopperClient(), HttpMethod.Post, "api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(ShopperClient(), HttpMethod.Put, "api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" })).Status);
    }

    [TestMethod]
    public async Task PlanCreationValidatesBrandAndInput()
    {
        var admin = AdminClient();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Post, "api/admin/plans", new { name = "Bad brand " + Run, monthlyPrice = 5, brandId = 99999 })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(admin, HttpMethod.Post, "api/admin/plans", new { name = "No brand " + Run, monthlyPrice = 5 })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(admin, HttpMethod.Post, "api/admin/plans", new { name = "Price " + Run, monthlyPrice = 5.123, brandId = 1 })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(admin, HttpMethod.Post, "api/admin/plans", new { name = " ", monthlyPrice = 5, brandId = 1 })).Status);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycle()
    {
        var plan1 = await NewPlan("Alpha", 9.99m);
        var plan2 = await NewPlan("Beta", 19.50m);
        var shopper = ShopperClient();
        var created = new List<int>();
        try
        {
            // duplicate plan
            Assert.AreEqual(HttpStatusCode.Conflict, (await Send(AdminClient(), HttpMethod.Post, "api/admin/plans", new { name = $"Test Alpha {Run}", monthlyPrice = 9.99, brandId = 1 })).Status);

            var plans = await Ok(shopper, HttpMethod.Get, "api/plans");
            var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
            CollectionAssert.IsSubsetOf(new[] { plan1.Handle, plan2.Handle }, handles);

            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Send(shopper, HttpMethod.Post, "api/subscriptions", new { planHandle = "no-such-plan" })).Status);

            var s1 = await Ok(shopper, HttpMethod.Post, "api/subscriptions", new { planHandle = plan1.Handle });
            var id1 = s1.GetProperty("subscriptionId").GetInt32();
            created.Add(id1);
            var s2 = await Ok(shopper, HttpMethod.Post, "api/subscriptions", new { planHandle = plan2.Handle });
            var id2 = s2.GetProperty("subscriptionId").GetInt32();
            created.Add(id2);
            Assert.AreNotEqual(id1, id2);
            Assert.AreEqual(HttpStatusCode.Conflict, (await Send(shopper, HttpMethod.Post, "api/subscriptions", new { planHandle = plan1.Handle })).Status);

            var page = await Ok(shopper, HttpMethod.Get, $"api/subscriptions/{id1}");
            Assert.AreEqual(plan1.Handle, page.GetProperty("planHandle").GetString());
            Assert.IsTrue(page.TryGetProperty("paid", out _));

            // another shopper cannot see it
            var other = As(ApiTokenHelper.GetUserToken("someone.else@example.com"));
            Assert.AreEqual(HttpStatusCode.NotFound, (await Send(other, HttpMethod.Get, $"api/subscriptions/{id1}")).Status);

            // usage: empty day, bad date
            var usage = await Ok(shopper, HttpMethod.Get, $"api/subscriptions/{id1}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
            Assert.AreEqual(0m, usage.GetProperty("totalQuantity").GetDecimal());
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(shopper, HttpMethod.Get, $"api/subscriptions/{id1}/usage?date=2025-02-30")).Status);

            // pause / resume
            var (ps, _) = await Send(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/pause");
            Console.WriteLine("pause status " + ps);
            if (ps == HttpStatusCode.OK)
            {
                await Ok(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/resume");
            }

            // cancel / restart / switch of a cancelled one
            var cancelled = await Ok(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/cancel");
            Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
            Assert.AreEqual(HttpStatusCode.Conflict, (await Send(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/cancel")).Status);
            var plan3 = await NewPlan("Gamma", 4m);
            var switched = await Ok(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/switch", new { planHandle = plan3.Handle });
            Assert.AreEqual(plan3.Handle, switched.GetProperty("planHandle").GetString());
            Assert.AreNotEqual("canceled", switched.GetProperty("state").GetString());
            Assert.AreEqual(HttpStatusCode.Conflict, (await Send(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/restart")).Status);
            var sw2 = await Ok(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/switch", new { planHandle = plan1.Handle });
            Assert.AreEqual(plan1.Handle, sw2.GetProperty("planHandle").GetString());
            await Ok(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/cancel");
            var restarted = await Ok(shopper, HttpMethod.Post, $"api/subscriptions/{id1}/restart");
            Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());

            // next billing date
            var date = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
            var nb = await Ok(AdminClient(), HttpMethod.Put, $"api/admin/subscriptions/{id1}/next-billing-date", new { date });
            Assert.AreEqual(date, nb.GetProperty("nextBillingDate").GetString());
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(AdminClient(), HttpMethod.Put, $"api/admin/subscriptions/{id1}/next-billing-date", new { date = "2020-01-01" })).Status);
        }
        finally
        {
            var client = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
            foreach (var id in created)
            {
                try { await client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }); } catch { }
            }
        }
    }

    [TestMethod]
    public async Task CurrencyPricing()
    {
        var plan = await NewPlan("Cur", 12m);
        var admin = AdminClient();
        var client = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        var site = (await client.Sites.ReadSite()).Site;
        Console.WriteLine("non primary currencies: " + string.Join(",", site.NonPrimaryCurrencies ?? []));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Post, $"api/admin/plans/{plan.Id}/currency-prices", new { currency = "XXX", price = 10 })).Status);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Post, "api/admin/plans/999999999/currency-prices", new { currency = "EUR", price = 10 })).Status);
        var cur = site.NonPrimaryCurrencies?.FirstOrDefault();
        if (cur == null) { Assert.Inconclusive("The sandbox site has no non-primary currencies."); return; }
        var ok = await Ok(admin, HttpMethod.Post, $"api/admin/plans/{plan.Id}/currency-prices", new { currency = cur, price = 10 });
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(admin, HttpMethod.Post, $"api/admin/plans/{plan.Id}/currency-prices", new { currency = cur, price = 10 })).Status);
    }

    [TestMethod]
    public async Task UsageForADayCountsOnlyThatDay()
    {
        var plan = await NewPlan("Use", 3m);
        var shopper = ShopperClient();
        var sub = await Ok(shopper, HttpMethod.Post, "api/subscriptions", new { planHandle = plan.Handle });
        var id = sub.GetProperty("subscriptionId").GetInt32();
        var client = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();
        try
        {
            var comps = await client.SubscriptionComponents.ListSubscriptionComponents(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id });
            var metered = comps.Select(c => c.Component).First(c => c!.Kind == MaxioAdvancedBilling.Models.Enums.ComponentKind.MeteredComponent)!;
            var recordedDays = new List<string>();
            decimal total = 0;
            foreach (var q in new[] { 3.0, 4.0 })
            {
                var u = await client.SubscriptionComponents.CreateUsage(new MaxioAdvancedBilling.Requests.SubscriptionComponents.CreateUsageOperationRequest
                {
                    SubscriptionIdOrReference = MaxioAdvancedBilling.Models.AnyOf.SubscriptionIdOrReference.Int(id),
                    ComponentId = MaxioAdvancedBilling.Models.AnyOf.ComponentIdModel.Int(metered.ComponentId!.Value),
                    Body = new MaxioAdvancedBilling.Models.CreateUsageRequest { Usage = new MaxioAdvancedBilling.Models.CreateUsage { Quantity = q } },
                });
                recordedDays.Add(u.Usage.CreatedAt!.Value.ToString("yyyy-MM-dd"));
                total += (decimal)q;
            }
            var day = recordedDays[0];
            Console.WriteLine("usage recorded on site day " + day);
            var body = await Ok(shopper, HttpMethod.Get, $"api/subscriptions/{id}/usage?date={day}");
            Assert.AreEqual(total, body.GetProperty("totalQuantity").GetDecimal());
            var other = DateOnly.ParseExact(day, "yyyy-MM-dd").AddDays(-1).ToString("yyyy-MM-dd");
            var empty = await Ok(shopper, HttpMethod.Get, $"api/subscriptions/{id}/usage?date={other}");
            Assert.AreEqual(0m, empty.GetProperty("totalQuantity").GetDecimal());
        }
        finally
        {
            try { await client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }); } catch { }
        }
    }
}
