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
/// These run against the real Maxio sandbox site configured through the Maxio: settings
/// (user-secrets / environment). Nothing is stubbed.
/// </summary>
[TestClass]
public class BillingEndpointsTests
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffEndpointsRefuseShoppers(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = JsonContent.Create(new { }) };
        var response = await Shopper().SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperSeesPlansAndSubscribesPausesSwitchesAndCancels()
    {
        var shopper = Shopper();
        var plans = await shopper.GetFromJsonAsync<JsonElement>("api/plans");
        var handles = plans.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()!).ToList();
        Assert.IsTrue(handles.Count >= 2, "the sandbox site needs at least two plans");

        var unknown = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan-" + Guid.NewGuid().ToString("N") });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        // use a plan the shopper does not hold yet
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handles[0] });
        if (created.StatusCode == HttpStatusCode.Conflict)
            created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handles[1] });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var sub = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = sub.GetProperty("id").GetInt32();
        var held = sub.GetProperty("planHandle").GetString();

        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = held });
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);

        var page = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}");
        Assert.IsTrue(page.TryGetProperty("paid", out _));

        // another shopper's subscription is not visible
        var other = await Admin().GetAsync($"api/subscriptions/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var badDate = await shopper.GetAsync($"api/subscriptions/{id}/usage?date=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, badDate.StatusCode);
        var usage = await shopper.GetFromJsonAsync<JsonElement>($"api/subscriptions/{id}/usage?date=2026-01-01");
        Assert.AreEqual(0m, usage.GetProperty("totalQuantity").GetDecimal());

        var resumeActive = await shopper.PostAsync($"api/subscriptions/{id}/resume", null);
        Assert.AreEqual(HttpStatusCode.Conflict, resumeActive.StatusCode);

        var target = handles.First(h => h != held);
        var switched = await shopper.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = target });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode, await switched.Content.ReadAsStringAsync());
        Assert.AreEqual(target, (await switched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planHandle").GetString());

        var cancelled = await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.AreEqual("canceled", (await cancelled.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        var restarted = await shopper.PostAsync($"api/subscriptions/{id}/restart", null);
        Assert.AreEqual(HttpStatusCode.OK, restarted.StatusCode);
        Assert.AreEqual("active", (await restarted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        var date = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd");
        var next = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date });
        Assert.AreEqual(HttpStatusCode.OK, next.StatusCode, await next.Content.ReadAsStringAsync());
        var past = await Admin().PutAsJsonAsync($"api/admin/subscriptions/{id}/next-billing-date", new { date = "2020-01-01" });
        Assert.AreEqual(HttpStatusCode.BadRequest, past.StatusCode);

        await shopper.PostAsync($"api/subscriptions/{id}/cancel", null);
    }

    [TestMethod]
    public async Task StaffAddPlanForCatalogBrandOnly()
    {
        var unknownBrand = await Admin().PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brandId = 9999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, unknownBrand.StatusCode);

        var name = "Test " + Guid.NewGuid().ToString("N")[..8];
        var created = await Admin().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 4.25m, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var plan = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(4.25m, plan.GetProperty("monthlyPrice").GetDecimal());

        var duplicate = await Admin().PostAsJsonAsync("api/admin/plans", new { name, monthlyPrice = 4.25m, brandId = 2 });
        Assert.AreEqual(HttpStatusCode.Conflict, duplicate.StatusCode);

        var notEnabled = await Admin().PostAsJsonAsync($"api/admin/plans/{plan.GetProperty("id").GetInt32()}/currency-prices",
            new { currency = "ZZZ", price = 3 });
        Assert.AreEqual(HttpStatusCode.BadRequest, notEnabled.StatusCode);
    }
}
