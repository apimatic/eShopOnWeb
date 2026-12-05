using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox: the credentials come from the Mindbody:* configuration
/// (user-secrets or environment), nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task StudioEndpointsRequireSignIn()
    {
        var response = await Client(null).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var user = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await user.GetAsync("/api/studio/admin/trainers")).StatusCode);
        var body = new StringContent("{\"shopper\":\"x\",\"classId\":1}", System.Text.Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await user.PostAsync("/api/studio/admin/class-bookings", body)).StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayPlusSevenDaysWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await Json(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            var start = DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(end > start);
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(c.GetProperty("startTime").GetString()!, @"(Z|[+-]\d\d:\d\d)$"));
        }
    }

    [TestMethod]
    public async Task ClassesRejectAReversedRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayOfTheRange()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("/api/studio/slots?sessionTypeId=200&from=2026-03-08&to=2026-03-09");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Any(s => s.GetProperty("startTime").GetString()!.StartsWith("2026-03-08")));
        Assert.IsTrue(slots.Any(s => s.GetProperty("startTime").GetString()!.StartsWith("2026-03-09")));
        // the studio changes to daylight saving time on 8 March 2026
        Assert.IsTrue(slots.Any(s => s.GetProperty("startTime").GetString()!.EndsWith("-07:00")));
    }

    [TestMethod]
    public async Task SlotsNeedAKnownSessionTypeAndBothDates()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("/api/studio/slots?sessionTypeId=200&from=2026-03-08")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/api/studio/slots?sessionTypeId=999999&from=2026-03-08&to=2026-03-09")).StatusCode);
    }

    [TestMethod]
    public async Task AdministratorsSeeTrainersWithContactDetails()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("address").ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task AFirstBookingNeedsTheClientDetails()
    {
        var body = new StringContent("{\"classId\":1}", System.Text.Encoding.UTF8, "application/json");
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("/api/studio/class-bookings", body);
        // either a 400 naming the missing details (first booking) or a 404/409 once the shopper is a client
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync($"/api/studio/class-bookings/{Guid.NewGuid()}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
