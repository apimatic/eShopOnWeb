using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox (credentials from the MINDBODY_* environment variables); inconclusive without them.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        if (!ProgramTest.SandboxConfigured) Assert.Inconclusive("Mindbody sandbox credentials are not in the environment.");
        var c = ProgramTest.NewClient;
        if (token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task ShopperEndpointsRequireSignIn()
    {
        var c = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/studio/slots?sessionType=200")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopperUserName = "a@b.co", classId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheFollowingSevenDays_WithOffsetTimes()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await c.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        var body = await Json(r);
        var from = DateTimeOffset.Parse(body.GetProperty("from").GetString()!);
        var to = DateTimeOffset.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(8, Math.Round((to - from).TotalDays));
        foreach (var item in body.GetProperty("items").EnumerateArray())
        {
            var start = DateTimeOffset.ParseExact(item.GetProperty("startTime").GetString()!, "yyyy-MM-dd'T'HH:mm:sszzz", null);
            var end = DateTimeOffset.ParseExact(item.GetProperty("endTime").GetString()!, "yyyy-MM-dd'T'HH:mm:sszzz", null);
            Assert.IsTrue(end > start);
            Assert.IsTrue(start >= from && start < to);
        }
    }

    [TestMethod]
    public async Task ClassesRejectABadRange()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await c.GetAsync("api/studio/classes?from=2026-12-10&to=2026-12-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await c.GetAsync("api/studio/classes?from=2026-12-10T10:00:00")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRange()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await c.GetAsync("api/studio/slots?sessionType=200&from=2027-02-01&to=2027-02-03");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        var days = (await Json(r)).GetProperty("items").EnumerateArray()
            .Select(i => DateTimeOffset.Parse(i.GetProperty("startTime").GetString()!).Date).Distinct().ToList();
        CollectionAssert.AreEqual(new[] { new DateTime(2027, 2, 1), new DateTime(2027, 2, 2), new DateTime(2027, 2, 3) }, days);
        Assert.AreEqual(HttpStatusCode.NotFound, (await c.GetAsync("api/studio/slots?sessionType=999999")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersCarryContactDetailsAndPaging()
    {
        var c = Client(ApiTokenHelper.GetAdminUserToken());
        var r = await c.GetAsync("api/studio/admin/trainers?limit=2");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        var body = await Json(r);
        Assert.AreEqual(2, body.GetProperty("items").GetArrayLength());
        Assert.IsTrue(body.GetProperty("hasMore").GetBoolean());
        foreach (var name in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode" })
            Assert.IsTrue(body.GetProperty("items")[0].TryGetProperty(name, out _), name);
    }

    [TestMethod]
    public async Task BookingAndCancelRefusalsAreClientErrorsWithAReason()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var r = await c.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 200, staffId = 1, locationId = 1, startTime = "2027-02-02T09:00:00" });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(r)).GetProperty("message").GetString()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await c.DeleteAsync("api/studio/class-bookings/not-a-number")).StatusCode);
    }
}
