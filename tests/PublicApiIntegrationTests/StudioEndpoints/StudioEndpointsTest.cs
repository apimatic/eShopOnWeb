using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassListNeedsASignedInCaller()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("GET", "/api/studio/admin/trainers")]
    [DataRow("POST", "/api/studio/admin/class-bookings")]
    public async Task StaffEndpointsAreForAdministratorsOnly(string method, string url)
    {
        var client = As(ApiTokenHelper.GetNormalUserToken());
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "POST" ? JsonContent.Create(new { shopper = "x", classId = 1 }) : null,
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndDates()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/slots");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassBookingNeedsTheClass()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/studio/class-bookings", new { });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFound()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("/api/studio/class-bookings/42");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesAreListedFromTheSandboxWithOffsets()
    {
        if (!ProgramTest.SandboxConfigured) Assert.Inconclusive("Mindbody sandbox credentials are not in the environment.");

        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2026-12-07&to=2026-12-14");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            // an ISO-8601 date-time that carries its UTC offset
            var start = c.GetProperty("startTime").GetString()!;
            StringAssert.Matches(start, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$"));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task TrainersAreListedForAdministrators()
    {
        if (!ProgramTest.SandboxConfigured) Assert.Inconclusive("Mindbody sandbox credentials are not in the environment.");

        var response = await As(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }
}
