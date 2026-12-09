using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox configured through the MINDBODY_* environment variables.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string Day(int offset) => DateTime.UtcNow.AddDays(offset).ToString("yyyy-MM-dd");

    [TestMethod]
    public async Task EveryStudioRouteNeedsAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        admin.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetArrayLength() > 0);
        Assert.IsTrue(doc.RootElement[0].TryGetProperty("email", out _));
        Assert.IsTrue(doc.RootElement[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task ClassesCarryIsoTimesWithOffsetAndNoneHasStarted()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetArrayLength() > 0);
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task ClassesRejectABackwardsRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync($"api/studio/classes?from={Day(5)}&to={Day(1)}");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsCoverEveryDayOfTheRangeWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync($"api/studio/slots?sessionTypeId=200&from={Day(2)}&to={Day(4)}");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var days = new System.Collections.Generic.HashSet<string>();
        foreach (var slot in doc.RootElement.EnumerateArray())
        {
            var start = slot.GetProperty("startTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(slot.GetProperty("endTime").GetString()!));
            days.Add(start[..10]);
        }

        Assert.AreEqual(3, days.Count);
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionTypeWith4xx()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync($"api/studio/slots?sessionTypeId=987654&from={Day(1)}&to={Day(2)}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingOfAnUnknownClassIsRefusedWith4xx()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).PostAsJsonAsync("api/studio/admin/class-bookings",
            new { shopper = "demouser-20b14d@microsoft.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesBookingIsRefused()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
