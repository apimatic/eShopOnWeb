using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the real Mindbody sandbox through the real SDK (nothing is stubbed).
/// The sandbox credentials come from the Mindbody:* settings (user-secrets of the PublicApi project, or the
/// Mindbody__* environment variables); without them the host refuses to start.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await Client(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimesForTodayAndSevenDays()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("isComplete").GetBoolean());
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            // ISO-8601 with a UTC offset, start before end
            var start = DateTimeOffset.Parse(item.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(item.GetProperty("endTime").GetString()!);
            Assert.IsTrue(item.GetProperty("startTime").GetString()!.EndsWith(start.ToString("zzz")));
            Assert.IsTrue(start < end);
            Assert.IsTrue(start > DateTimeOffset.UtcNow.AddMinutes(-1), "classes already started cannot be attended");
            Assert.IsTrue(start < DateTimeOffset.UtcNow.AddDays(9));
        }
    }

    [TestMethod]
    public async Task RejectsABadDateRange()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=not-a-date")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01")).StatusCode);
    }

    [TestMethod]
    public async Task SessionTimesFollowTheStudiosClockAcrossDaylightSaving()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=23&from=2027-03-13&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var starts = doc.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => DateTimeOffset.Parse(i.GetProperty("startTime").GetString()!)).ToList();
        Assert.IsTrue(starts.Count > 0);
        // The same wall-clock time has a different offset after the spring-forward on 2027-03-14.
        var offsets = starts.GroupBy(s => s.Date).Select(g => g.First().Offset).Distinct().ToList();
        Assert.IsTrue(offsets.Count > 1, "offset must change across the daylight-saving switch");
    }

    [TestMethod]
    public async Task SessionTypeMustBeAOneToOneType()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?sessionTypeId=987654&from=2027-01-01&to=2027-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("items").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task OnlyAdministratorsBookForAShopper()
    {
        var body = new { shopper = "demouser-ad634a@microsoft.com", classId = 1 };
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Client(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync("api/studio/admin/class-bookings", body)).StatusCode);
        // An administrator naming a class that is not in the timetable is refused with a reason.
        var refused = await Client(ApiTokenHelper.GetAdminUserToken()).PostAsJsonAsync("api/studio/admin/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.NotFound, refused.StatusCode);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesBookingIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
