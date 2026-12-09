using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the real Mindbody sandbox site named by the Mindbody: settings. Nothing is stubbed.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => As(ApiTokenHelper.GetNormalUserToken());

    private static HttpClient Admin() => As(ApiTokenHelper.GetAdminUserToken());

    private const string OffsetDateTime = @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)$";

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesListWithOffsetsAndNothingPast()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            var startText = c.GetProperty("startTime").GetString()!;
            var endText = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(Regex.IsMatch(startText, OffsetDateTime), startText);
            Assert.IsTrue(Regex.IsMatch(endText, OffsetDateTime), endText);
            Assert.IsTrue(DateTimeOffset.Parse(endText) > DateTimeOffset.Parse(startText));
            Assert.IsTrue(DateTimeOffset.Parse(startText) > DateTimeOffset.UtcNow);
        }
    }

    [TestMethod]
    public async Task ClassesRejectBackwardsRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-02-10&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "must not be before");
    }

    [TestMethod]
    public async Task SlotsNeedASessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?from=2030-02-01&to=2030-02-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsFollowTheSessionTypeGridWithOffsets()
    {
        var day = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await Shopper().GetAsync($"api/studio/slots?sessionTypeId=264&from={day}&to={day}");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var s in slots)
        {
            var startText = s.GetProperty("startTime").GetString()!;
            Assert.IsTrue(Regex.IsMatch(startText, OffsetDateTime), startText);
            Assert.AreEqual(TimeSpan.FromMinutes(30), DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(startText));
        }
    }

    [TestMethod]
    public async Task SlotsForAnUnofferedSessionTypeAreNotFound()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=2&from=2030-02-01&to=2030-02-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AdminBookingNeedsAnExistingStudioClient()
    {
        var response = await Admin().PostAsJsonAsync("api/studio/admin/class-bookings",
            new { shopper = "nobody-" + Guid.NewGuid().ToString("N") + "@example.com", classId = 19364 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheClientDetails()
    {
        var client = As(ApiTokenHelper.GetTokenFor("new-" + Guid.NewGuid().ToString("N") + "@example.com"));
        var classes = await client.GetFromJsonAsync<JsonElement>("api/studio/classes");
        var id = classes.GetProperty("classes")[0].GetProperty("id").GetInt32();
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = id });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "first booking");
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotYoursIsRefused()
    {
        var response = await Shopper().DeleteAsync("api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
