using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Talks to the real Maxio sandbox through the real host (credentials come from user-secrets, never from this repo).
/// </summary>
[TestClass]
public class BillingEndpointsSandboxTest
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Console.WriteLine($"{(int)r.StatusCode} {r.RequestMessage?.Method} {r.RequestMessage?.RequestUri?.AbsolutePath}: {text}");
        return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Creates a metered component for the plan's family and records usage on the subscription; returns the recorded day (site-local).</summary>
    private static async Task<DateTime> RecordUsageAsSomeoneElse(int subscriptionId, int productId, int quantity)
    {
        var key = Environment.GetEnvironmentVariable("MAXIO_API_KEY");
        var sub = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN");
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(sub)) Assert.Inconclusive("MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN are not set.");
        using var http = new HttpClient { BaseAddress = new Uri($"https://{sub}.chargify.com/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{key}:x")));
        var product = JsonDocument.Parse(await http.GetStringAsync($"products/{productId}.json")).RootElement.GetProperty("product");
        var familyId = product.GetProperty("product_family").GetProperty("id").GetInt32();
        var comps = JsonDocument.Parse(await http.GetStringAsync($"subscriptions/{subscriptionId}/components.json")).RootElement;
        var existing = comps.EnumerateArray().Select(c => c.GetProperty("component")).FirstOrDefault(c => c.GetProperty("kind").GetString() == "metered_component");
        int componentId;
        if (existing.ValueKind == JsonValueKind.Undefined)
        {
            var created = await http.PostAsJsonAsync($"product_families/{familyId}/metered_components.json",
                new { metered_component = new { name = "Test API calls", unit_name = "call", pricing_scheme = "per_unit", prices = new[] { new { starting_quantity = 1, unit_price = "0.10" } } } });
            created.EnsureSuccessStatusCode();
            componentId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("component").GetProperty("id").GetInt32();
        }
        else componentId = existing.GetProperty("component_id").GetInt32();
        var usage = await http.PostAsJsonAsync($"subscriptions/{subscriptionId}/components/{componentId}/usages.json", new { usage = new { quantity, memo = "integration test" } });
        usage.EnsureSuccessStatusCode();
        var at = JsonDocument.Parse(await usage.Content.ReadAsStringAsync()).RootElement.GetProperty("usage").GetProperty("created_at").GetDateTimeOffset();
        return at.Date;
    }

    [TestMethod]
    public async Task NoTokenIsRefused()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotCreatePlans()
    {
        var r = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync("api/admin/plans", new { name = "x", price = 1, brandId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task PlanWithUnknownBrandIsRefusedWith4xx()
    {
        var r = await Client(ApiTokenHelper.GetAdminUserToken()).PostAsJsonAsync("api/admin/plans", new { name = "Nope", price = 5, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task CurrencyNotEnabledOnTheSiteIsRefusedWithAReason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var plan = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Cur {Guid.NewGuid():N}"[..12], price = 5m, brandId = 1 }));
        var r = await admin.PostAsJsonAsync($"api/admin/plans/{plan.GetProperty("id").GetInt32()}/currency-prices", new { currency = "ZZZ", price = 9 });
        var body = await Json(r);
        Assert.IsTrue((int)r.StatusCode is >= 400 and < 500, "a currency the site does not have is a 4xx");
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("Message").GetString()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 9 })).StatusCode);
    }

    [TestMethod]
    public async Task FullSubscriptionLifecycle()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var stranger = Client(ApiTokenHelper.GetAdminUserToken()); // another user (admin acts as a shopper too)

        var suffix = Guid.NewGuid().ToString("N")[..8];
        // 8: staff add two plans
        var planA = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test A {suffix}", price = 10.5m, brandId = 1 }));
        var planB = await Json(await admin.PostAsJsonAsync("api/admin/plans", new { name = $"Test B {suffix}", price = 20m, brandId = 2 }));
        var handleA = planA.GetProperty("handle").GetString()!;
        var handleB = planB.GetProperty("handle").GetString()!;
        Assert.AreEqual(1050, planA.GetProperty("priceInCents").GetInt32());

        // 1: plans list
        var plans = await Json(await shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handleA));

        // 2: subscribe (twice at once -> same subscription)
        var both = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }),
            shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA }));
        var s1 = await Json(both[0]);
        var s2 = await Json(both[1]);
        Assert.AreEqual(HttpStatusCode.Created, both[0].StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, both[1].StatusCode);
        Assert.AreEqual(s1.GetProperty("id").GetInt32(), s2.GetProperty("id").GetInt32());
        var id = s1.GetProperty("id").GetInt32();

        // a second plan at once is allowed
        var other = await Json(await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleB }));
        Assert.AreNotEqual(id, other.GetProperty("id").GetInt32());

        // unknown plan -> 404
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + suffix })).StatusCode);

        // 3: page
        var page = await Json(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.AreEqual(handleA, page.GetProperty("planHandle").GetString());
        Assert.IsFalse(page.GetProperty("paid").GetBoolean(), "an unpaid first invoice is owed");

        // other users cannot see it
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.GetAsync($"api/subscriptions/{id}")).StatusCode);

        // 4: pause / resume
        var paused = await Json(await shopper.PostAsync($"api/subscriptions/{id}/pause", null));
        Assert.AreEqual("on_hold", paused.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/pause", null)).StatusCode);
        var resumed = await Json(await shopper.PostAsync($"api/subscriptions/{id}/resume", null));
        Assert.AreNotEqual("on_hold", resumed.GetProperty("state").GetString());

        // 7: usage. Another system records usage in Maxio: play that part directly against the sandbox.
        var recorded = await RecordUsageAsSomeoneElse(id, planA.GetProperty("id").GetInt32(), 7);
        var today = recorded.ToString("yyyy-MM-dd");
        var usage = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={today}"));
        var comp = usage.GetProperty("components").EnumerateArray().Single();
        Assert.AreEqual(7, comp.GetProperty("totalQuantity").GetDecimal());
        var other_day = await Json(await shopper.GetAsync($"api/subscriptions/{id}/usage?date={recorded.AddDays(-1):yyyy-MM-dd}"));
        Assert.AreEqual(0, other_day.GetProperty("components").EnumerateArray().Single().GetProperty("entries").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=nope")).StatusCode);

        // 10: next billing date (staff)
        var when = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd");
        var billed = await Json(await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = when }));
        Assert.IsTrue(billed.GetProperty("nextBillingAt").GetString()!.StartsWith(when));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = when })).StatusCode);

        // 6: switch
        var switched = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB }));
        Assert.AreEqual(handleB, switched.GetProperty("planHandle").GetString());

        // 5: cancel / restart / switch while cancelled
        var cancelled = await Json(await shopper.PostAsync($"api/subscriptions/{id}/cancel", null));
        Assert.AreEqual("canceled", cancelled.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        var switchedBack = await Json(await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA }));
        Assert.AreEqual(handleA, switchedBack.GetProperty("planHandle").GetString());
        var restarted = await Json(await shopper.PostAsync($"api/subscriptions/{id}/restart", null));
        Assert.AreNotEqual("canceled", restarted.GetProperty("state").GetString());
    }
}
