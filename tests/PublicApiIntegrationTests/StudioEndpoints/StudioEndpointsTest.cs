using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox; the credentials come from configuration, never from this file.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientWith(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminSeesTrainersWithContactDetails()
    {
        var response = await ClientWith(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextWeekWithOffsets()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            StringAssert.Matches(start, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(Z|[+-]\d\d:\d\d)$"));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.UtcNow);
        }
    }

    [TestMethod]
    public async Task ClassesRejectABadDateWithA4xx()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=tomorrow");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndARange()
    {
        var client = ClientWith(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2030-01-02&to=2030-01-01")).StatusCode);
    }

    [TestMethod]
    public async Task BookingNeedsAClassId()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/class-bookings", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
