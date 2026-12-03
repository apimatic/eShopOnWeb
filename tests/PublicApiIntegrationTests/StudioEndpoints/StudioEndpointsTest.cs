using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

// These tests call the real Mindbody sandbox (credentials come from the Mindbody: configuration section,
// i.e. user-secrets). They only read, or send requests that are refused before anything is written.
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientWith(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesListsTodayAndNextWeekByDefaultWithOffsets()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            // ISO-8601 date-time with a UTC offset: parseable as DateTimeOffset and not ending in a bare local time
            var start = c.GetProperty("startTime").GetString()!;
            Assert.IsTrue(start.EndsWith('Z') || start[^6] is '+' or '-', start);
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task ClassesRejectReversedRange()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionType()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsRefuseAClassSessionType()
    {
        // 9 is a group-class session type, not a one-to-one session.
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?sessionTypeId=9");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorSeesTrainersWithContactDetails()
    {
        var response = await ClientWith(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/admin/class-bookings", Json("""{"shopper":"admin@microsoft.com","classId":1}"""));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingRefusesUnknownShopper()
    {
        var response = await ClientWith(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/studio/admin/class-bookings", Json("""{"shopper":"nobody@example.com","classId":1}"""));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        // Refused for the missing details before any booking or client is written.
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/class-bookings", Json("""{"classId":1}"""));
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, body);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesOrUnknownBookingIsNotFound()
    {
        var client = ClientWith(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/appointment-bookings/1")).StatusCode);
    }
}
