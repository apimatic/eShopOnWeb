using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the real Mindbody sandbox (nothing is stubbed); the credentials come from the
/// MINDBODY_* environment variables the test host maps into the Mindbody: settings.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static void AssertIsoWithOffset(string value)
    {
        // 2026-12-10T09:15:00-08:00
        StringAssert.Matches(value, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}([+-]\d{2}:\d{2}|Z)$"));
    }

    [TestMethod]
    public async Task StudioEndpointsRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7Days()
    {
        var response = await Shopper().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);

        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        foreach (var c in body.GetProperty("classes").EnumerateArray())
        {
            AssertIsoWithOffset(c.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(c.GetProperty("spacesLeft").GetInt32() > 0, "a full class is not one a shopper can attend");
            var day = DateOnly.Parse(c.GetProperty("startTime").GetString()![..10]);
            Assert.IsTrue(day >= from && day <= to);
        }
    }

    [TestMethod]
    public async Task ClassesForASingleDayStayOnThatDay()
    {
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2).ToString("yyyy-MM-dd");
        var response = await Shopper().GetAsync($"/api/studio/classes?from={day}&to={day}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        foreach (var c in body.GetProperty("classes").EnumerateArray())
            Assert.AreEqual(day, c.GetProperty("startTime").GetString()![..10]);
    }

    [TestMethod]
    public async Task ClassesRejectAReversedRangeWithAReason()
    {
        var response = await Shopper().GetAsync("/api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "must not be before");
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRangeWithOffsets()
    {
        var from = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var to = from.AddDays(2);
        // 264 = "Personal Training Consult", an online appointment session type of the sandbox site.
        var response = await Shopper().GetAsync($"/api/studio/slots?sessionTypeId=264&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        var slots = body.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        Assert.AreEqual(3, days.Count);
        foreach (var s in slots)
        {
            AssertIsoWithOffset(s.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(s.GetProperty("endTime").GetString()!);
        }
    }

    [TestMethod]
    public async Task SlotsRefuseASessionTypeTheStudioDoesNotOffer()
    {
        var response = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=987654&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("/api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.IsTrue(body.GetProperty("trainers").GetArrayLength() > 0);
        Assert.IsTrue(body.GetProperty("trainers")[0].TryGetProperty("email", out _));
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await Shopper().PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopperUserName = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesOrUnknownBookingIsNotFound()
    {
        var response = await Shopper().DeleteAsync("/api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
