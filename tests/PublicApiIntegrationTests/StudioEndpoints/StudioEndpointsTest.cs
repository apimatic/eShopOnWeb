using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the real Mindbody sandbox (credentials from the Mindbody: settings, i.e. user-secrets).</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesCarryIsoTimesWithOffset()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("complete").GetBoolean());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(DateTimeOffset.TryParse(c.GetProperty("startTime").GetString(), out _));
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(c.GetProperty("startTime").GetString()!, @"(Z|[+-]\d{2}:\d{2})$"));
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(c.GetProperty("endTime").GetString()!, @"(Z|[+-]\d{2}:\d{2})$"));
        }
    }

    [TestMethod]
    public async Task ClassesRejectBackwardsRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2030-02-01&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("/api/studio/slots?sessionTypeId=200&from=2030-01-07&to=2030-01-08");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        Assert.IsTrue(slots[0].GetProperty("startTime").GetString()!.StartsWith("2030-01-07"));
        Assert.IsTrue(slots[slots.GetArrayLength() - 1].GetProperty("startTime").GetString()!.StartsWith("2030-01-08"));
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("complete").GetBoolean());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 100);
    }

    [TestMethod]
    public async Task FirstBookingNeedsNewClientDetails()
    {
        var token = ApiTokenHelper.GetNormalUserToken();
        var response = await Client(token).PostAsync("/api/studio/class-bookings",
            new StringContent("{\"classId\":1}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("/api/studio/class-bookings/12345");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
