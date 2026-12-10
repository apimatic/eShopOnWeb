using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox, using the credentials in user-secrets (Mindbody:*).</summary>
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
    public async Task StudioEndpointsNeedASignedInCaller()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await As(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        admin.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task ClassesListDefaultsToEightDaysWithOffsets()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(DateTimeOffset.TryParse(c.GetProperty("startTime").GetString(), out _));
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$|Z$"));
            StringAssert.Matches(c.GetProperty("endTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$|Z$"));
        }
    }

    [TestMethod]
    public async Task ClassesRangeIsValidated()
    {
        var client = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2030-01-02&to=2030-01-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=nonsense")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsAreListedPerDay()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?sessionTypeId=23&from=2030-01-07&to=2030-01-08");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        Assert.AreEqual(2, new System.Collections.Generic.HashSet<string>(
            System.Linq.Enumerable.Select(slots.EnumerateArray(), s => s.GetProperty("startTime").GetString()![..10])).Count);
    }

    [TestMethod]
    public async Task AFirstBookingNeedsTheNewClientDetails()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
    }
}
