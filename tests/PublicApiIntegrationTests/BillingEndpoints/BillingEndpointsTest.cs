using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests talk to the real Maxio sandbox (no stubs). Credentials come from the Maxio: configuration
/// section, which the test host reads from the PublicApi user-secrets.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string Token(string user, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, user) };
        foreach (var r in roles) claims.Add(new Claim(ClaimTypes.Role, r));
        var handler = new JwtSecurityTokenHandler();
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)),
                SecurityAlgorithms.HmacSha256Signature),
        };
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static HttpClient Shopper(string user) => ClientFor(Token(user));

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRejectShoppers()
    {
        var client = Shopper("shopper@example.com");
        var plan = await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        var price = await client.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 });
        var date = await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2099-01-01" });
        Assert.AreEqual(HttpStatusCode.Forbidden, plan.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, price.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    [TestMethod]
    public async Task CreatePlanRejectsBrandOutsideTheCatalog()
    {
        var response = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "Ghost brand " + Guid.NewGuid().ToString("N"), monthlyPrice = 5.5, brandId = 99999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageRejectsBadDate()
    {
        var response = await Shopper("shopper@example.com").GetAsync("api/subscriptions/1/usage?date=11/12/2026");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = Admin();

        // 8. staff add two plans (each belongs to a catalog brand)
        var planA = await CreatePlan(admin, $"Test A {suffix}", 10.50m);
        var planB = await CreatePlan(admin, $"Test B {suffix}", 20m);

        // 1. plans: the new ones are offered
        var shopperName = $"shopper-{suffix}@example.com";
        var shopper = Shopper(shopperName);
        var plans = await Body(await shopper.GetAsync("api/plans"));
        var handles = new List<string>();
        foreach (var p in plans.GetProperty("plans").EnumerateArray()) handles.Add(p.GetProperty("handle").GetString()!);
        CollectionAssert.IsSubsetOf(new[] { planA.Handle, planB.Handle }, handles);

        // 2. subscribe without card details; a second subscribe to the same plan is refused; another plan is fine
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.Handle });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await Body(created);
        var id = sub.GetProperty("id").GetInt32();
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = planA.Handle })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + suffix })).StatusCode);

        // 3. subscription page: a fresh invoice-collected subscription owes money; other shoppers cannot see it
        var page = await Body(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(planA.Handle, page.GetProperty("planHandle").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean());
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper($"other-{suffix}@example.com").GetAsync($"api/subscriptions/{id}")).StatusCode);

        // 4. pause and resume
        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode, await pause.Content.ReadAsStringAsync());
        Assert.AreEqual("on_hold", (await Body(pause)).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode, await resume.Content.ReadAsStringAsync());

        // 6. switch plan on a live subscription
        var sw = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planB.Handle });
        Assert.AreEqual(HttpStatusCode.OK, sw.StatusCode, await sw.Content.ReadAsStringAsync());
        Assert.AreEqual(planB.Handle, (await Body(sw)).GetProperty("planHandle").GetString());

        // 7. usage for a day (no metered components on these plans: an empty, well-formed answer)
        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode, await usage.Content.ReadAsStringAsync());
        Assert.AreEqual(id, (await Body(usage)).GetProperty("subscriptionId").GetInt32());

        // 10. staff set the next billing date
        var next = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var nbd = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        Assert.AreEqual(HttpStatusCode.OK, nbd.StatusCode, await nbd.Content.ReadAsStringAsync());
        var past = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2001-01-01" });
        Assert.AreEqual(HttpStatusCode.BadRequest, past.StatusCode);

        // 5. cancel, switch while canceled, restart
        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", (await Body(cancel)).GetProperty("state").GetString());

        var swCanceled = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = planA.Handle });
        Assert.AreEqual(HttpStatusCode.OK, swCanceled.StatusCode, await swCanceled.Content.ReadAsStringAsync());
        Assert.AreEqual(planA.Handle, (await Body(swCanceled)).GetProperty("planHandle").GetString());

        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restart.StatusCode, await restart.Content.ReadAsStringAsync());
        Assert.AreNotEqual("canceled", (await Body(restart)).GetProperty("state").GetString());

        // leave the sandbox tidy
        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task CurrencyPriceAgainstSandbox()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = Admin();
        var plan = await CreatePlan(admin, $"Test C {suffix}", 12.34m);

        var response = await admin.PostAsJsonAsync($"api/admin/plans/{plan.Id}/currency-prices", new { currency = "EUR", price = 11.25 });
        var text = await response.Content.ReadAsStringAsync();
        // 200 when the sandbox site has EUR enabled; otherwise a 400 that names the allowed currencies.
        Assert.IsTrue(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, text);
        if (response.StatusCode == HttpStatusCode.OK)
            Assert.AreEqual(11.25m, JsonDocument.Parse(text).RootElement.GetProperty("price").GetDecimal());

        var bad = await admin.PostAsJsonAsync($"api/admin/plans/{plan.Id}/currency-prices", new { currency = "euro", price = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        var unknownPlan = await admin.PostAsJsonAsync("api/admin/plans/999999999/currency-prices", new { currency = "EUR", price = 1 });
        Assert.IsTrue(unknownPlan.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest);
    }

    private record PlanRef(int Id, string Handle);

    private static async Task<PlanRef> CreatePlan(HttpClient admin, string name, decimal price)
    {
        var response = await admin.PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = price, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Body(response);
        Assert.AreEqual(price, body.GetProperty("monthlyPrice").GetDecimal());
        Assert.AreEqual(1, body.GetProperty("brandId").GetInt32());
        return new PlanRef(body.GetProperty("id").GetInt32(), body.GetProperty("handle").GetString()!);
    }
}
