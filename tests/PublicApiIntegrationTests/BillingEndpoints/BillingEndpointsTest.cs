using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Components;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Runs through the real app against the Maxio sandbox. Nothing is stubbed.</summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin => As(ApiTokenHelper.GetAdminUserToken());
    private static HttpClient Shopper => As(ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> NewPlan(string label, decimal price = 5m, int brandId = 1)
    {
        var name = $"{label} {Guid.NewGuid():N}"[..24];
        var r = await Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brandId });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        return (await Json(r)).GetProperty("handle").GetString()!;
    }

    [TestMethod]
    public async Task PlansRequireAToken_AndStaffRoutesRequireTheAdministratorRole()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/plans")).StatusCode);
        var r = await Shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        r = await Shopper.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        r = await Shopper.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanMustUseACatalogBrand_AndAnswersTheSameWhenRepeated()
    {
        var bad = await Admin.PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 5, brandId = 999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);

        var name = $"Repeat {Guid.NewGuid():N}"[..20];
        var tasks = Enumerable.Range(0, 3).Select(_ => Admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 6.5, brandId = 2 })).ToArray();
        var responses = await Task.WhenAll(tasks);
        foreach (var r in responses) Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var ids = (await Task.WhenAll(responses.Select(Json))).Select(j => j.GetProperty("id").GetInt32()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);

        var listed = await Json(await Shopper.GetAsync("api/plans"));
        Assert.IsTrue(listed.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("id").GetInt32() == ids[0] && p.GetProperty("brandId").GetInt32() == 2));
    }

    [TestMethod]
    public async Task SubscriptionLifecycle()
    {
        var planA = await NewPlan("LifeA", 4.5m);
        var planB = await NewPlan("LifeB", 9m);
        var shopper = Shopper;

        // Subscribe twice at once: one subscription, success for both callers.
        var both = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }),
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA }));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var ids = (await Task.WhenAll(both.Select(Json))).Select(j => j.GetProperty("id").GetInt32()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);
        var id = ids[0];

        // A second plan at the same time is a second subscription.
        var second = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planB });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreNotEqual(id, (await Json(second)).GetProperty("id").GetInt32());

        // Unknown plan -> 4xx.
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);

        // Page, with paid = false because money is still owed.
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual("active", page.GetProperty("state").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // Someone else's subscription does not exist for the caller.
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        // Pause / resume, each repeatable.
        for (var i = 0; i < 2; i++)
            Assert.AreEqual("on_hold", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null))).GetProperty("state").GetString());
        for (var i = 0; i < 2; i++)
            Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null))).GetProperty("state").GetString());

        // Switch while active.
        var sw = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB }));
        Assert.AreEqual(planB, sw.GetProperty("planHandle").GetString());

        // Cancel, then switch the cancelled subscription back: it is on the new plan.
        Assert.AreEqual("canceled", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null))).GetProperty("state").GetString());
        var swc = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planA });
        Assert.AreEqual(HttpStatusCode.OK, swc.StatusCode, await swc.Content.ReadAsStringAsync());
        Assert.AreEqual(planA, (await Json(swc)).GetProperty("planHandle").GetString());
        Assert.AreEqual(planA, (await Json(await shopper.GetAsync($"api/subscriptions/{id}"))).GetProperty("planHandle").GetString());

        // Restart.
        Assert.AreEqual("active", (await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null))).GetProperty("state").GetString());

        // Staff set the next billing date.
        var date = DateTime.UtcNow.Date.AddDays(40);
        var nb = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = DateOnly.FromDateTime(date).ToString("yyyy-MM-dd") });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await nb.Content.ReadAsStringAsync());
        Assert.IsTrue((await Json(nb)).GetProperty("nextBillingDate").GetString()!.StartsWith(date.ToString("yyyy-MM-dd")));
        var past = await Admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.BadRequest, past.StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceIsRefusedWithAReasonWhenTheSiteDoesNotHaveTheCurrency()
    {
        var plan = await NewPlan("Cur");
        var listed = await Json(await Shopper.GetAsync("api/plans"));
        var id = listed.GetProperty("plans").EnumerateArray().First(p => p.GetProperty("handle").GetString() == plan).GetProperty("id").GetInt32();
        var r = await Admin.PostAsJsonAsync($"api/admin/plans/{id}/currency-prices", new { currency = "EUR", price = 4.25 });
        // Either the site has EUR (200) or the refusal carries a reason (4xx) - never a 5xx.
        Assert.IsTrue((int)r.StatusCode is 200 or 422, await r.Content.ReadAsStringAsync());
        if (r.StatusCode == HttpStatusCode.OK) Assert.AreEqual(4.25, (await Json(r)).GetProperty("price").GetDouble(), 0.001);
        else Assert.IsTrue((await Json(r)).GetProperty("Message").GetString()!.Length > 0);
    }

    [TestMethod]
    public async Task UsageForASingleDay()
    {
        var client = ProgramTest.Service<MaxioAdvancedBillingClient>();
        var handle = await NewPlan("Usage", 3m, 3);

        var family = (await client.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest()))
            .Select(f => f.ProductFamily).First(f => f!.Handle == "eshop-brand-3")!;
        var compHandle = $"meter-{Guid.NewGuid():N}"[..20];
        var comp = await client.Components.CreateMeteredComponent(new CreateMeteredComponentRequest
        {
            ProductFamilyId = family.Id!.Value.ToString(),
            Body = new CreateMeteredComponent
            {
                MeteredComponent = new MeteredComponent
                {
                    Name = "API calls " + compHandle,
                    UnitName = "call",
                    Handle = compHandle,
                    PricingScheme = MaxioAdvancedBilling.Models.Enums.PricingScheme.PerUnit,
                    UnitPrice = "0.01",
                },
            },
        });
        var componentId = comp.Component.Id!.Value;

        var sub = await Json(await Shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle }));
        var id = sub.GetProperty("id").GetInt32();

        // "Another system" records usage in Maxio.
        await client.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = componentId,
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 7, Memo = "test" } },
        });
        await client.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = componentId,
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 5, Memo = "test2" } },
        });

        var site = (await client.Sites.ReadSite()).Site;
        var today = DateTimeOffset.UtcNow.ToOffset(
            (await client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id })).Subscription.CreatedAt!.Value.Offset);
        var day = DateOnly.FromDateTime(today.DateTime).ToString("yyyy-MM-dd");
        var u = await Json(await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={day}"));
        Assert.AreEqual(2, u.GetProperty("entries").GetArrayLength(), u.ToString());
        Assert.AreEqual(12m, u.GetProperty("totalsByComponent").EnumerateObject().Sum(p => p.Value.GetDecimal()));

        var other = DateOnly.FromDateTime(today.DateTime.AddDays(-3)).ToString("yyyy-MM-dd");
        var none = await Json(await Shopper.GetAsync($"api/subscriptions/{id}/usage?date={other}"));
        Assert.AreEqual(0, none.GetProperty("entries").GetArrayLength());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper.GetAsync($"api/subscriptions/{id}/usage")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin.GetAsync($"api/subscriptions/{id}/usage?date={day}")).StatusCode);
        _ = site;
    }
}
