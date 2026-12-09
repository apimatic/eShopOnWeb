using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs the studio endpoints against the real Mindbody sandbox (credentials come from the environment).</summary>
[TestClass]
public class StudioSandboxEndpointTests
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d([+-]\d\d:\d\d|Z)$");

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7DaysWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task ClassRangeOver31DaysIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2026-12-01&to=2027-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "31 days");
    }

    [TestMethod]
    public async Task SlotsNeedASessionType()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/slots?from=2026-12-14&to=2026-12-14");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingWithoutProfileIsRefused()
    {
        var body = new StringContent("{\"classId\":1}", Encoding.UTF8, "application/json");
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("/api/studio/class-bookings", body);
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, "a request the app cannot carry out is a 4xx");
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers?limit=5");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("totalResults").GetInt32() >= doc.RootElement.GetProperty("returned").GetInt32());
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var body = new StringContent("{\"shopper\":\"x@example.com\",\"classId\":1}", Encoding.UTF8, "application/json");
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("/api/studio/admin/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotYoursLooksLikeNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("/api/studio/class-bookings/123456");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
