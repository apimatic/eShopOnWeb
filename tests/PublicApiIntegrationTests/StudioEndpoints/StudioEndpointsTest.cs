using System;
using System.Linq;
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
/// Runs against the Mindbody sandbox: the settings come from user-secrets (or the Mindbody__* environment
/// variables), nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex OffsetDateTime = new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$");

    private static HttpClient Shopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient Admin()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task RequiresSignIn()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/studio/class-bookings", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffFeaturesAreForAdministratorsOnly()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/studio/admin/class-bookings", Json("{\"shopper\":\"x\",\"classId\":1}"))).StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesForTodayAndTheNextSevenDaysWithOffsetTimes()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(OffsetDateTime.IsMatch(start), start);
            Assert.IsTrue(OffsetDateTime.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task RefusesAnInvertedRangeWithAReason()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task RefusesAnUnreadableDateWith400()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=not-a-date");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndDates()
    {
        var response = await Shopper().GetAsync("api/studio/slots");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingWithoutProfileIsRefusedNamingTheMissingFields()
    {
        var response = await Shopper().PostAsync("api/studio/class-bookings", Json("{\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "birthDate");
        StringAssert.Contains(body, "referredBy");
    }

    [TestMethod]
    public async Task AdministratorSeesEveryTrainer()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
        Assert.IsFalse(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotTheCallersIsNotFound()
    {
        var response = await Shopper().DeleteAsync("api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
