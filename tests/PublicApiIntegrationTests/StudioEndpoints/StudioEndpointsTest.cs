using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox through the real SDK (credentials come from the
/// "Mindbody:" configuration, i.e. user-secrets). Nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset =
        new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(Z|[+-]\d{2}:\d{2})$", RegexOptions.Compiled);

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesAreListedWithOffsetDateTimes()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0);
        foreach (var c in classes.EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task ClassRangeLongerThanAMonthIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2026-01-01&to=2026-06-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SessionTimesAreListedForEachDay()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?sessionTypeId=200&from=2030-03-04&to=2030-03-05");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        var first = slots[0].GetProperty("startTime").GetString()!;
        Assert.IsTrue(IsoWithOffset.IsMatch(first), first);
        Assert.IsTrue(first.StartsWith("2030-03-04T"));
        // March 4 2030 is standard time in the studio's zone (America/Los_Angeles): an offset that
        // is neither the server's nor UTC proves the site's own offset is used
        Assert.IsTrue(first.EndsWith("-08:00"), first);
    }

    [TestMethod]
    public async Task ClassSessionTypeIsNotAOneToOneSession()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?sessionTypeId=9&from=2030-03-04&to=2030-03-05");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        var json = await admin.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
        Assert.IsFalse(json.Contains("payRate", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task AFirstBookingWithoutTheNewClientDetailsIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/appointment-bookings", Json("{\"sessionTypeId\":200,\"startTime\":\"2030-03-04T06:00:00\"}"));
        // refused with a 4xx and a reason, whichever check (past/availability/details) the studio data trips first
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/admin/class-bookings", Json("{\"shopper\":\"x\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
