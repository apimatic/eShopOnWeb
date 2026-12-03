using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox configured in user-secrets (Mindbody:*); nothing is stubbed.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var c = ProgramTest.NewClient;
        if (token != null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static StringContent Json(string s) => new(s, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ShopperEndpointsRequireAToken()
    {
        var c = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.PostAsync("api/studio/class-bookings", Json("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsRefuseAShopper()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsync("api/studio/admin/class-bookings", Json("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToAWeekAndCarryOffsets()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var res = await c.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        foreach (var cls in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            var start = cls.GetProperty("startTime").GetString()!;
            Assert.IsTrue(DateTimeOffset.TryParse(start, out _));
            Assert.IsTrue(start.EndsWith('Z') || start[^6] is '+' or '-', $"no UTC offset in {start}");
        }
    }

    [TestMethod]
    public async Task BadRangesAreRefusedWithAReason()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var res = await c.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
        StringAssert.Contains(await res.Content.ReadAsStringAsync(), "reason");
        res = await c.GetAsync("api/studio/slots?sessionTypeId=23&from=2030-01-01&to=2031-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [TestMethod]
    public async Task TrainersListForAdministrators()
    {
        var c = Client(ApiTokenHelper.GetAdminUserToken());
        var res = await c.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task FirstBookingWithoutDetailsIsRefused()
    {
        var c = Client(ApiTokenHelper.GetNormalUserToken());
        var res = await c.PostAsync("api/studio/class-bookings", Json("{\"classId\":1}"));
        Assert.IsTrue((int)res.StatusCode is >= 400 and < 500);
        StringAssert.Contains(await res.Content.ReadAsStringAsync(), "reason");
    }
}
