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

/// <summary>These run against the Mindbody sandbox (credentials come from the environment, see ProgramTest).</summary>
[TestClass]
public class StudioEndpointsTest
{
    // Every time the app returns is ISO-8601 with an explicit UTC offset, e.g. 2026-12-12T07:00:00-08:00
    private static readonly Regex OffsetDateTime = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$");

    private static HttpClient Shopper() => Authorized(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Authorized(ApiTokenHelper.GetAdminUserToken());

    private static HttpClient Authorized(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDays()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        var body = await ReadAsync(response);

        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        foreach (var cls in body.GetProperty("classes").EnumerateArray())
        {
            var start = cls.GetProperty("startTime").GetString()!;
            var end = cls.GetProperty("endTime").GetString()!;
            Assert.IsTrue(OffsetDateTime.IsMatch(start), start);
            Assert.IsTrue(OffsetDateTime.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow.AddMinutes(-1), "past classes are not offered");
        }
    }

    [TestMethod]
    public async Task ClassesHonourTheRequestedRange()
    {
        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await Shopper().GetAsync($"api/studio/classes?from={from}&to={to}");
        response.EnsureSuccessStatusCode();
        var body = await ReadAsync(response);
        foreach (var cls in body.GetProperty("classes").EnumerateArray())
        {
            var day = cls.GetProperty("startTime").GetString()![..10];
            Assert.IsTrue(string.CompareOrdinal(day, from) >= 0 && string.CompareOrdinal(day, to) <= 0, day);
        }
    }

    [TestMethod]
    public async Task ClassesRefuseABackwardsRangeWithAReason()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2026-12-20&to=2026-12-10");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "before");
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOfEveryDayWithTheSiteOffset()
    {
        // 273 is a one-to-one session type of the sandbox site; its start times do not depend on a trainer being free.
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=273&from=2027-03-13&to=2027-03-14");
        response.EnsureSuccessStatusCode();
        var slots = (await ReadAsync(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var slot in slots)
        {
            Assert.IsTrue(OffsetDateTime.IsMatch(slot.GetProperty("startTime").GetString()!));
            Assert.IsTrue(OffsetDateTime.IsMatch(slot.GetProperty("endTime").GetString()!));
        }

        // The studio changes to daylight saving on 2027-03-14: the offset follows the date.
        Assert.IsTrue(slots.Any(s => s.GetProperty("startTime").GetString()!.StartsWith("2027-03-13") && s.GetProperty("startTime").GetString()!.EndsWith("-08:00")));
        Assert.IsTrue(slots.Any(s => s.GetProperty("startTime").GetString()!.StartsWith("2027-03-14") && s.GetProperty("startTime").GetString()!.EndsWith("-07:00")));
    }

    [TestMethod]
    public async Task SlotsNeedARange()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=273");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=987654&from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        var trainers = (await ReadAsync(response)).GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheClientDetails()
    {
        var response = await Shopper().PostAsync("api/studio/class-bookings", Json("{\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "client.dateOfBirth");
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await Shopper().PostAsync("api/studio/admin/class-bookings", Json("{\"shopper\":\"x\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotYoursIsNotFound()
    {
        var response = await Shopper().DeleteAsync("api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        response = await Shopper().DeleteAsync("api/studio/appointment-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task UnreadableBodyIsABadRequestNotAServerError()
    {
        var response = await Shopper().PostAsync("api/studio/class-bookings", Json("{not json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
