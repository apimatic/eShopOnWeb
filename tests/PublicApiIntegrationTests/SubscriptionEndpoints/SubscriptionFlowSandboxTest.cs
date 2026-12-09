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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox site (credentials come from the Maxio: configuration section, i.e. user-secrets
/// or environment variables). Nothing is stubbed. The tests are skipped when no credentials are configured.
/// </summary>
[TestClass]
public class SubscriptionFlowSandboxTest
{
    private static string Token(string name, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, name) };
        foreach (var r in roles) claims.Add(new Claim(ClaimTypes.Role, r));
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature),
        }));
    }

    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task Expect(HttpResponseMessage r, HttpStatusCode code)
    {
        if (r.StatusCode != code)
            Assert.Fail($"expected {(int)code} but got {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
    }

    [TestMethod]
    public async Task RequiresSignIn_AndStaffRole()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/subscriptions/1")).StatusCode);

        var shopper = As(Token("demouser@microsoft.com"));
        var forbidden = await shopper.PostAsJsonAsync("/api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [TestMethod]
    public async Task FullLifecycle_AgainstSandbox()
    {
        var admin = As(Token("admin@microsoft.com", "Administrators"));
        var shopper = As(Token("demouser@microsoft.com"));
        var stranger = As(Token("stranger@example.com"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // staff add two plans for catalog brand 1; unknown brand is refused with a reason
        var bad = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Nope " + suffix, monthlyPrice = 5, brandId = 99999 });
        await Expect(bad, HttpStatusCode.UnprocessableEntity);

        var created = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Plan A " + suffix, monthlyPrice = 12.50, brandId = 1 });
        await Expect(created, HttpStatusCode.Created);
        var planA = await Json(created);
        var handleA = planA.GetProperty("handle").GetString()!;

        var createdB = await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Plan B " + suffix, monthlyPrice = 20, brandId = 1 });
        await Expect(createdB, HttpStatusCode.Created);
        var handleB = (await Json(createdB)).GetProperty("handle").GetString()!;

        // the same plan twice is refused
        await Expect(await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Plan A " + suffix, monthlyPrice = 12.50, brandId = 1 }),
            HttpStatusCode.Conflict);

        // shopper sees both plans
        var plans = await Json(await shopper.GetAsync("/api/plans"));
        var handles = new List<string>();
        foreach (var p in plans.GetProperty("plans").EnumerateArray()) handles.Add(p.GetProperty("handle").GetString()!);
        CollectionAssert.IsSubsetOf(new[] { handleA, handleB }, handles);

        // a plan that is not offered cannot be subscribed to
        await Expect(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "not-a-plan-" + suffix }),
            HttpStatusCode.UnprocessableEntity);

        // subscribe to both plans at once
        var subA = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA });
        await Expect(subA, HttpStatusCode.Created);
        var viewA = await Json(subA);
        var idA = viewA.GetProperty("id").GetInt32();
        var subB = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleB });
        await Expect(subB, HttpStatusCode.Created);
        var idB = (await Json(subB)).GetProperty("id").GetInt32();
        Assert.AreNotEqual(idA, idB);

        // a second subscribe to the same plan is refused
        await Expect(await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = handleA }), HttpStatusCode.Conflict);

        // subscription page: includes paid, and belongs to the shopper only
        var page = await shopper.GetAsync($"/api/subscriptions/{idA}");
        await Expect(page, HttpStatusCode.OK);
        var pageJson = await Json(page);
        Assert.IsTrue(pageJson.TryGetProperty("paid", out var paid) && paid.ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.AreEqual(handleA, pageJson.GetProperty("planHandle").GetString());
        await Expect(await stranger.GetAsync($"/api/subscriptions/{idA}"), HttpStatusCode.NotFound);
        await Expect(await stranger.PostAsync($"/api/subscriptions/{idA}/cancel", null), HttpStatusCode.NotFound);

        // usage: a metered day with no usage is an empty answer; a malformed date is refused
        await Expect(await shopper.GetAsync($"/api/subscriptions/{idA}/usage?date=2026-12-01"), HttpStatusCode.OK);
        await Expect(await shopper.GetAsync($"/api/subscriptions/{idA}/usage?date=12/01/2026"), HttpStatusCode.BadRequest);

        // staff move the billing date; a past date is refused
        var when = DateTimeOffset.UtcNow.AddDays(40).Date.AddHours(15);
        var iso = new DateTimeOffset(when, TimeSpan.Zero).ToString("yyyy-MM-dd'T'HH:mm:ssK");
        await Expect(await admin.PutAsJsonAsync($"/api/admin/subscriptions/{idA}/next-billing-date", new { nextBillingDate = "2020-01-01T00:00:00Z" }),
            HttpStatusCode.UnprocessableEntity);
        var moved = await admin.PutAsJsonAsync($"/api/admin/subscriptions/{idA}/next-billing-date", new { nextBillingDate = iso });
        await Expect(moved, HttpStatusCode.OK);

        // pause / resume
        await Expect(await shopper.PostAsync($"/api/subscriptions/{idA}/resume", null), HttpStatusCode.Conflict);
        await Expect(await shopper.PostAsync($"/api/subscriptions/{idA}/pause", null), HttpStatusCode.OK);
        await Expect(await shopper.PostAsync($"/api/subscriptions/{idA}/resume", null), HttpStatusCode.OK);

        // cancel / restart
        await Expect(await shopper.PostAsync($"/api/subscriptions/{idA}/restart", null), HttpStatusCode.Conflict);
        var cancelled = await shopper.PostAsync($"/api/subscriptions/{idA}/cancel", null);
        await Expect(cancelled, HttpStatusCode.OK);
        Assert.AreEqual("canceled", (await Json(cancelled)).GetProperty("state").GetString());
        await Expect(await shopper.PostAsync($"/api/subscriptions/{idA}/cancel", null), HttpStatusCode.Conflict);

        // switch a cancelled subscription: it ends on the new plan
        var switched = await shopper.PostAsJsonAsync($"/api/subscriptions/{idA}/switch", new { planHandle = handleB });
        await Expect(switched, HttpStatusCode.OK);
        var swJson = await Json(switched); Console.WriteLine("SWITCHED " + swJson);
        Assert.AreEqual(handleB, swJson.GetProperty("planHandle").GetString());
        await Expect(await shopper.PostAsJsonAsync($"/api/subscriptions/{idA}/switch", new { planHandle = handleB }), HttpStatusCode.Conflict);

        var restarted = await shopper.PostAsync($"/api/subscriptions/{idA}/restart", null);
        await Expect(restarted, HttpStatusCode.OK);
    }

    [TestMethod]
    public async Task CurrencyPrice_IsRefusedWithAReason_WhenMaxioDoesNotAcceptIt()
    {
        var admin = As(Token("admin@microsoft.com", "Administrators"));
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var plan = await Json(await admin.PostAsJsonAsync("/api/admin/plans", new { name = "Cur " + suffix, monthlyPrice = 9.99, brandId = 1 }));
        var id = plan.GetProperty("id").GetInt32();

        // unknown plan
        await Expect(await admin.PostAsJsonAsync("/api/admin/plans/987654321/currency-prices", new { currency = "EUR", price = 9 }), HttpStatusCode.NotFound);

        // the sandbox site defines no other currency, so Maxio refuses; the caller gets a 4xx with Maxio's reason
        var r = await admin.PostAsJsonAsync($"/api/admin/plans/{id}/currency-prices", new { currency = "EUR", price = 9 });
        Assert.IsTrue(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity, await r.Content.ReadAsStringAsync());
        if (r.StatusCode == HttpStatusCode.UnprocessableEntity)
            StringAssert.Contains((await Json(r)).GetProperty("reason").GetString(), "currency");
    }
}
