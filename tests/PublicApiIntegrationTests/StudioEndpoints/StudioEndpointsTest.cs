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

/// <summary>These run against the Mindbody sandbox (credentials come from the MINDBODY_* environment variables).</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ClassesNeedASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await Json(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            // an ISO-8601 date-time that carries its UTC offset
            var start = c.GetProperty("startTime").GetString()!;
            Assert.IsTrue(DateTimeOffset.TryParse(start, out _));
            Assert.IsTrue(start.EndsWith("Z") || start[^6] == '+' || start[^6] == '-', start);
            Assert.IsTrue(c.TryGetProperty("endTime", out _));
        }
        var days = classes.Select(c => c.GetProperty("startTime").GetString()![..10]).Distinct().Count();
        Assert.IsTrue(days <= 8);
    }

    [TestMethod]
    public async Task ClassesRejectAnInvertedRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRangeWithTheOffsetOfThatDay()
    {
        // 2027-03-14 is the day the US clocks go forward: the offset must follow the day
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(slots.Any(s => s.StartsWith("2027-03-13") && s.EndsWith("-08:00")));
        Assert.IsTrue(slots.Any(s => s.StartsWith("2027-03-14") && s.EndsWith("-07:00")));
    }

    [TestMethod]
    public async Task SlotsNeedAKnownSessionTypeAndDates()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=1&from=2027-03-13&to=2027-03-14")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=200")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String || t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsAndNeedsAKnownShopper()
    {
        var json = "{\"shopper\":\"nobody-at-all@example.com\",\"classId\":1}";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/admin/class-bookings", Body(json))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Client(ApiTokenHelper.GetAdminUserToken()).PostAsync("api/studio/admin/class-bookings", Body(json))).StatusCode);
    }

    [TestMethod]
    public async Task ABookingWithoutAClassIdIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/class-bookings", Body("{}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFound()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/appointment-bookings/1")).StatusCode);
    }
}
