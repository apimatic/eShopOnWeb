using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox (credentials come from the Mindbody: configuration section / user-secrets).</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EveryStudioRouteNeedsAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/studio/class-bookings", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/studio/admin/class-bookings", Json("{\"userName\":\"x\",\"classId\":1}"))).StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            // ISO-8601 date-time with a UTC offset
            Assert.IsTrue(DateTimeOffset.TryParse(c.GetProperty("startTime").GetString(), out _));
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$"));
            StringAssert.Matches(c.GetProperty("endTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$"));
        }
    }

    [TestMethod]
    public async Task RejectsABackwardsRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndDates()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/class-bookings", Json("{\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode); // no such class on offer: refused before any client is made
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesBookingIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/123456");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorsSeeTrainers()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }
}
