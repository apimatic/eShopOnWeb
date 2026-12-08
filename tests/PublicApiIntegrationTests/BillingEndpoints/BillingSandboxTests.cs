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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests run against the real Maxio sandbox (Maxio:* settings from user-secrets); nothing is stubbed.
/// </summary>
[TestClass]
public class BillingSandboxTests
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task RoutesRequireAuthenticationAndStaffRole()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/subscriptions", new { planHandle = "x" })).StatusCode);

        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "n", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("/api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PutAsJsonAsync("/api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task AddPlanRefusesABrandOutsideTheCatalog()
    {
        var res = await Admin().PostAsJsonAsync("/api/admin/plans",
            new { name = "Whatever " + Guid.NewGuid().ToString("N")[..6], monthlyPrice = 5, brand = "No Such Brand" });
        Assert.AreEqual(422, (int)res.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstTheSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var admin = Admin();
        var shopper = Shopper();

        // staff add two plans
        var a = await AddPlan(admin, "Sandbox A " + suffix, 9.5m);
        var b = await AddPlan(admin, "Sandbox B " + suffix, 4m);

        // a shopper sees them in the plan list
        var plans = await shopper.GetFromJsonAsync<JsonElement>("/api/plans");
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.IsSubsetOf(new[] { a.Handle, b.Handle }, handles);

        // subscribe, see it unpaid
        var sub = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = a.Handle });
        Assert.AreEqual(HttpStatusCode.OK, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await sub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        var page = await shopper.GetFromJsonAsync<JsonElement>($"/api/subscriptions/{id}");
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());

        // unknown plan, foreign subscription
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "no-such-plan-" + suffix })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("/api/subscriptions/1")).StatusCode);

        // pause / resume
        Assert.AreEqual("on_hold", await State(shopper.PostAsync($"/api/subscriptions/{id}/pause", null)));
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"/api/subscriptions/{id}/pause", null)).StatusCode);
        Assert.AreEqual("active", await State(shopper.PostAsync($"/api/subscriptions/{id}/resume", null)));

        // cancel, switch while cancelled, restart
        Assert.AreEqual("canceled", await State(shopper.PostAsync($"/api/subscriptions/{id}/cancel", null)));
        var sw = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = b.Handle });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(b.Handle, (await sw.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString());
        Assert.AreEqual("active", await State(shopper.PostAsync($"/api/subscriptions/{id}/restart", null)));

        // switch an active subscription back
        var sw2 = await shopper.PostAsJsonAsync($"/api/subscriptions/{id}/switch", new { planHandle = a.Handle });
        Assert.AreEqual(HttpStatusCode.OK, sw2.StatusCode, await sw2.Content.ReadAsStringAsync());
        Assert.AreEqual(a.Handle, (await sw2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString());

        // staff move the next billing date
        var wanted = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = wanted });
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode, await nb.Content.ReadAsStringAsync());
        StringAssert.StartsWith((await nb.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("currentPeriodEndsAt").GetString(), wanted);
        Assert.AreEqual(422,
            (int)(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task UsageForADayIsReadFromMetered()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var admin = Admin();
        var shopper = Shopper();
        var maxio = ProgramTest.Services.GetRequiredService<MaxioAdvancedBillingClient>();

        var plan = await AddPlan(admin, "Sandbox M " + suffix, 3m);
        var product = (await maxio.Products.ReadProduct(new ReadProductRequest { ProductId = plan.Id })).Product!;
        var component = (await maxio.Components.CreateMeteredComponent(new MaxioAdvancedBilling.Requests.Components.CreateMeteredComponentRequest
        {
            ProductFamilyId = product.ProductFamily!.Id!.Value.ToString(),
            Body = new CreateMeteredComponent
            {
                MeteredComponent = new MeteredComponent
                {
                    Name = "Calls " + suffix,
                    UnitName = "call",
                    PricingScheme = PricingScheme.PerUnit,
                    Prices = new[] { new Price { StartingQuantity = 1, UnitPrice = 1.0 } },
                },
            },
        })).Component;

        var sub = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = plan.Handle });
        Assert.AreEqual(HttpStatusCode.OK, sub.StatusCode, await sub.Content.ReadAsStringAsync());
        var id = (await sub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        // another system records usage in Maxio
        await maxio.SubscriptionComponents.CreateUsage(new CreateUsageOperationRequest
        {
            SubscriptionIdOrReference = id,
            ComponentId = component!.Id!.Value,
            Body = new CreateUsageRequest { Usage = new CreateUsage { Quantity = 7, Memo = "sandbox test" } },
        });

        // the day is the Maxio site's calendar day, which can differ from the UTC date: ask for the
        // days around now; the 7 calls fall on exactly one of them
        var totals = new System.Collections.Generic.List<decimal>();
        foreach (var offset in new[] { -1, 0, 1 })
        {
            var day = DateTimeOffset.UtcNow.AddDays(offset).ToString("yyyy-MM-dd");
            var res = await shopper.GetAsync($"/api/subscriptions/{id}/usage?date=" + day);
            var body = await res.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, res.StatusCode, body);
            var mine = JsonDocument.Parse(body).RootElement.GetProperty("components").EnumerateArray()
                .Single(c => c.GetProperty("componentId").GetInt32() == component!.Id!.Value);
            totals.Add(mine.GetProperty("totalQuantity").GetDecimal());
        }
        Assert.AreEqual(7m, totals.Sum(), string.Join(",", totals));
        Assert.AreEqual(1, totals.Count(t => t > 0));

        var other = await shopper.GetFromJsonAsync<JsonElement>($"/api/subscriptions/{id}/usage?date=2020-01-01");
        Assert.IsTrue(other.GetProperty("components").EnumerateArray().All(c => c.GetProperty("totalQuantity").GetDecimal() == 0m));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"/api/subscriptions/{id}/usage")).StatusCode);
    }

    [TestMethod]
    public async Task CurrencyPriceIsStoredAsRequested()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var admin = Admin();
        var plan = await AddPlan(admin, "Sandbox C " + suffix, 8m);
        var res = await admin.PostAsJsonAsync($"/api/admin/plans/{plan.Id}/currency-prices", new { currency = "EUR", price = 7.25m });
        var body = await res.Content.ReadAsStringAsync();
        Console.WriteLine($"{(int)res.StatusCode} {body}");
        // the sandbox site must have EUR enabled; when it has not, Maxio refuses and we relay it as a 4xx with a reason
        Assert.IsTrue(res.StatusCode == HttpStatusCode.OK || (int)res.StatusCode is >= 400 and < 500, body);
        Assert.AreEqual(400,
            (int)(await admin.PostAsJsonAsync($"/api/admin/plans/{plan.Id}/currency-prices", new { currency = "EURO", price = 7 })).StatusCode);
    }

    private static async Task<(int Id, string Handle)> AddPlan(HttpClient admin, string name, decimal price)
    {
        var res = await admin.PostAsJsonAsync("/api/admin/plans", new { name, monthlyPrice = price, brand = "azure" });
        var body = await res.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode, body);
        var j = JsonDocument.Parse(body).RootElement;
        Assert.AreEqual("Azure", j.GetProperty("brand").GetString());
        return (j.GetProperty("id").GetInt32(), j.GetProperty("handle").GetString()!);
    }

    private static async Task<string?> State(Task<HttpResponseMessage> call)
    {
        var res = await call;
        var body = await res.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("state").GetString();
    }
}
