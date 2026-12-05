using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

/// <summary>
/// End-to-end against the real Maxio sandbox site configured through user-secrets (Maxio:*). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Console.WriteLine($"{(int)r.StatusCode} {r.RequestMessage?.Method} {r.RequestMessage?.RequestUri?.AbsolutePath} {text}");
        return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffEndpoints()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = ".NET" });
        Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [TestMethod]
    public async Task StaffRejectsUnknownBrand()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var r = await admin.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "No such brand " + Guid.NewGuid() });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionLifecycleAgainstSandbox()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());

        var brands = await Body(await shopper.GetAsync("api/catalog-brands"));
        var brand = brands.GetProperty("catalogBrands")[0].GetProperty("name").GetString();

        string Suffix() => Guid.NewGuid().ToString("N")[..8];
        var planA = await Body(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test A " + Suffix(), monthlyPrice = 12.5m, brand }));
        var planB = await Body(await admin.PostAsJsonAsync("api/admin/plans", new { name = "Test B " + Suffix(), monthlyPrice = 20m, brand }));
        var handleA = planA.GetProperty("handle").GetString();
        var handleB = planB.GetProperty("handle").GetString();

        var plans = await Body(await shopper.GetAsync("api/plans"));
        Assert.IsTrue(plans.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == handleA));

        var sub = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        var subJson = await Body(sub);
        Assert.AreEqual(HttpStatusCode.Created, sub.StatusCode);
        var id = subJson.GetProperty("id").GetInt32();

        var dup = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handleA });
        Assert.AreEqual(HttpStatusCode.Conflict, dup.StatusCode);

        var page = await Body(await shopper.GetAsync($"api/subscriptions/{id}"));
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        // someone else's / unknown subscription
        var other = await shopper.GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var usage = await shopper.GetAsync($"api/subscriptions/{id}/usage?date={DateTime.UtcNow:yyyy-MM-dd}");
        await Body(usage);
        Assert.AreEqual(HttpStatusCode.OK, usage.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync($"api/subscriptions/{id}/usage?date=2024-02-30")).StatusCode);

        var pause = await shopper.PostAsync($"api/subscriptions/{id}/pause", null);
        await Body(pause);
        Assert.IsTrue(pause.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity);
        if (pause.StatusCode == HttpStatusCode.OK)
        {
            var resume = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
            await Body(resume);
            Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode);
        }
        else
        {
            Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/resume", null)).StatusCode);
        }

        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleB });
        await Body(switched);
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);

        var next = DateTime.UtcNow.Date.AddDays(10).ToString("yyyy-MM-dd");
        var nb = await admin.PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = next });
        await Body(nb);
        Assert.AreEqual(HttpStatusCode.OK, nb.StatusCode);

        var cancel = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        await Body(cancel);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);

        var switchCancelled = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = handleA });
        await Body(switchCancelled);

        var restart = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        await Body(restart);

        var planId = planA.GetProperty("id").GetInt32();
        var cur = await admin.PostAsJsonAsync($"api/admin/plans/{planId}/currency-prices", new { currency = "EUR", price = 11.25m });
        await Body(cur);
    }
}
