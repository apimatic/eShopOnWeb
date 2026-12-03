using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox (credentials come from the Mindbody: configuration section, i.e. user-secrets).
/// Nothing here is stubbed.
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

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EveryStudioRouteNeedsASignedInCaller()
    {
        var client = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/studio/class-bookings", Json(new { classId = 1 }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/studio/admin/class-bookings", Json(new { shopper = "a", classId = 1 }))).StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsetTimes()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            foreach (var field in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(field).GetString()!;
                // ISO-8601 date-time WITH a UTC offset (not offset-less)
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _) && (text.EndsWith("Z") || text[^6] is '+' or '-'), text);
            }
        }
    }

    [TestMethod]
    public async Task ARangeLongerThanAMonthIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2026-01-01&to=2026-06-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRangeForAnAppointmentSessionType()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?sessionTypeId=23&from=2030-03-09&to=2030-03-11");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var starts = doc.RootElement.GetProperty("slots").EnumerateArray()
            .Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)).ToList();
        Assert.AreEqual(3, starts.Select(s => s.Date).Distinct().Count());
        Assert.IsTrue(doc.RootElement.GetProperty("slots").EnumerateArray().All(s =>
            DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)));
    }

    [TestMethod]
    public async Task SlotsRefuseASessionTypeThatIsNotOneToOne()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?sessionTypeId=9&from=2030-03-09&to=2030-03-09");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersCarryTheirContactDetails()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _) && trainers[0].TryGetProperty("email", out _));
    }

    [TestMethod]
    public async Task ABookingForANonExistentClassIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).PostAsync("api/studio/admin/class-bookings", Json(new { shopper = "nobody@nowhere.example", classId = 1 }));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ACancelOfSomeoneElsesBookingIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/999999999");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
