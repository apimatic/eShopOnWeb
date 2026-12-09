using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox (credentials come from user-secrets / the Mindbody: configuration
/// section); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static System.Net.Http.HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    // A date-time with an explicit offset, e.g. 2026-12-10T07:00:00-08:00 or ...Z
    private static readonly Regex IsoWithOffset =
        new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultRangeListsClassesWithOffsetTimes()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task ClassesRejectsABadDateAndAnInvertedRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=tomorrow")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRangeWithOffsetTimes()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2030-03-09&to=2030-03-11");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var days = new System.Collections.Generic.HashSet<string>();
        foreach (var s in doc.RootElement.GetProperty("slots").EnumerateArray())
        {
            var start = s.GetProperty("startTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start));
            Assert.IsTrue(DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(start));
            days.Add(start[..10]);
        }
        CollectionAssert.AreEquivalent(new[] { "2030-03-09", "2030-03-10", "2030-03-11" }, new System.Collections.Generic.List<string>(days));
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndDates()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?from=2030-03-09&to=2030-03-11")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=1&from=2030-03-09&to=2030-03-11")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsync("api/studio/admin/class-bookings",
            new System.Net.Http.StringContent("{\"shopperUserName\":\"x\",\"classId\":1}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingWithoutTheClientDetailsIsRefusedWithAReason()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsync("api/studio/class-bookings",
            new System.Net.Http.StringContent("{\"classId\":1}", System.Text.Encoding.UTF8, "application/json"));
        // 400 (details missing) or 404 (no such class) - always a 4xx with a message, never a 5xx.
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message", StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesOrUnknownBookingIsNotFound()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/appointment-bookings/1")).StatusCode);
    }
}
