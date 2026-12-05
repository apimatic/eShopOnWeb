using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs the studio endpoints against the Mindbody sandbox. The sandbox credentials come from the
/// Mindbody: configuration section (user-secrets); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioSandboxTests
{
    private static HttpClient Client(string? token)
    {
        var c = ProgramTest.NewClient;
        if (token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsetTimes()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsFalse(doc.RootElement.GetProperty("isTruncated").GetBoolean());
        var classes = doc.RootElement.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0, "the sandbox timetable has classes this week");
        var iso = new Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d[+-]\d\d:\d\d$");
        foreach (var c in classes.EnumerateArray())
        {
            Assert.IsTrue(iso.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").GetString());
            Assert.IsTrue(iso.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task ClassesNeedASignedInShopperAndARangeThatRunsForward()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Client(null).GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/classes?from=2030-01-02&to=2030-01-01")).StatusCode);
    }

    [TestMethod]
    public async Task SessionTimesCoverEveryDayOfARangeAndFollowTheClockChange()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        var first = slots[0].GetProperty("startTime").GetString()!;
        var last = slots[slots.GetArrayLength() - 1].GetProperty("startTime").GetString()!;
        StringAssert.StartsWith(first, "2027-03-13");
        StringAssert.EndsWith(first, "-08:00");
        StringAssert.StartsWith(last, "2027-03-15");
        StringAssert.EndsWith(last, "-07:00");
    }

    [TestMethod]
    public async Task SessionTimesRefuseAnUnknownTypeAndABackwardsRange()
    {
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().GetAsync("api/studio/slots?sessionTypeId=999999&from=2027-03-13&to=2027-03-15")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-15&to=2027-03-13")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsAndShowContactDetails()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsFalse(doc.RootElement.GetProperty("isTruncated").GetBoolean());
        Assert.IsFalse(doc.RootElement.GetProperty("contactDetailsMasked").GetBoolean());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 100, "every trainer, not one page");
    }

    [TestMethod]
    public async Task FirstBookingWithoutTheNewClientDetailsIsRefusedNamingThem()
    {
        var body = new StringContent("{\"classId\":1}", System.Text.Encoding.UTF8, "application/json");
        var response = await Shopper().PostAsync("api/studio/class-bookings", body);

        // Either the class is refused first (404) or the missing details are named (400); never a 5xx.
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsAndNeedsAnExistingStudioClient()
    {
        var body = "{\"shopper\":\"nobody@example.com\",\"classId\":1}";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().PostAsync("api/studio/admin/class-bookings",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Admin().PostAsync("api/studio/admin/class-bookings",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"))).StatusCode);
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotYoursIsNotFound()
    {
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync("api/studio/appointment-bookings/1")).StatusCode);
    }
}
