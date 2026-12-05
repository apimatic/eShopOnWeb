using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox through the real SDK (nothing is stubbed). They need the sandbox credentials in the
/// environment (MINDBODY_API_KEY, MINDBODY_SITE_ID, MINDBODY_USERNAME, MINDBODY_PASSWORD) or in user-secrets.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Shopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient Admin()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }

    private static readonly System.Text.RegularExpressions.Regex IsoWithOffset =
        new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d[+-]\d\d:\d\d$");

    [TestMethod]
    public async Task EveryStudioEndpointNeedsASignedInCaller()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync($"api/studio/class-bookings/{Guid.NewGuid()}")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task ListsTheClassesOfTodayAndTheNext7DaysWithOffsetTimes()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = json.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.IsTrue(items.Count > 0, "the sandbox studio has classes in the coming week");
        foreach (var item in items)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(item.GetProperty("startTime").GetString()!), item.ToString());
            Assert.IsTrue(IsoWithOffset.IsMatch(item.GetProperty("endTime").GetString()!), item.ToString());
        }
        var from = DateOnly.Parse(json.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(json.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
    }

    [TestMethod]
    public async Task ListsSessionTimesForEveryDayOfAnyRange()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-15");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = json.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(items.Any(i => i.StartsWith("2027-03-13")) && items.Any(i => i.StartsWith("2027-03-14")) && items.Any(i => i.StartsWith("2027-03-15")));
        Assert.IsTrue(items.All(i => IsoWithOffset.IsMatch(i)));
        // the studio observes daylight-saving time: the offset changes between the 13th and the 15th
        Assert.AreNotEqual(items.First(i => i.StartsWith("2027-03-13"))[^6..], items.First(i => i.StartsWith("2027-03-15"))[^6..]);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-15&to=2027-03-13")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().GetAsync("api/studio/slots?sessionTypeId=1&from=2027-03-13&to=2027-03-15")).StatusCode);
    }

    [TestMethod]
    public async Task AdministratorSeesTheTrainersWithTheirContactDetails()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = json.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.IsTrue(items.Count > 0);
        Assert.IsTrue(items.Any(i => i.GetProperty("mobilePhone").ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task AFirstBookingWithoutTheNewClientDetailsIsRefusedWithAReason()
    {
        var response = await Shopper().PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(body.Contains("message"), body);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesOrAnUnknownBookingIsNotFound()
    {
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync($"api/studio/class-bookings/{Guid.NewGuid()}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync("api/studio/appointment-bookings/not-a-guid")).StatusCode);
    }

    [TestMethod]
    public async Task BookingAndCancellingAClassIsSafeToRepeatAndToRace()
    {
        var shopper = Shopper();
        var list = await shopper.GetFromJsonAsync<JsonElement>("api/studio/classes");
        var open = list.GetProperty("items").EnumerateArray()
            .Where(c => !c.GetProperty("isFull").GetBoolean() && DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!) > DateTimeOffset.UtcNow.AddHours(2))
            .ToList();
        Assert.IsTrue(open.Count > 0, "needs an open class in the next week");
        var classId = open[^1].GetProperty("id").GetInt32();

        var unique = Guid.NewGuid().ToString("N")[..8];
        var request = new
        {
            classId,
            firstName = "Test" + unique,
            lastName = "Shopper",
            email = $"test{unique}@example.com",
            homeLocationId = 1,
            addressLine1 = "1 Test Street",
            city = "Austin",
            state = "TX",
            postalCode = "78701",
            birthDate = "1990-04-05",
            mobilePhone = "5125550101",
            referral = "Google",
        };

        // the app resends when it gets no answer: the same request, at the same moment, many times
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Shopper().PostAsJsonAsync("api/studio/class-bookings", request)));
        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), string.Join(" | ", responses.Select(r => (int)r.StatusCode)));
        var ids = (await Task.WhenAll(responses.Select(async r => (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetString()))).Distinct().ToList();
        Assert.AreEqual(1, ids.Count, "every caller gets the one booking");

        var cancels = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Shopper().DeleteAsync($"api/studio/class-bookings/{ids[0]}")));
        Assert.IsTrue(cancels.All(r => r.StatusCode == HttpStatusCode.NoContent));
        Assert.AreEqual(HttpStatusCode.NoContent, (await Shopper().DeleteAsync($"api/studio/class-bookings/{ids[0]}")).StatusCode);
    }

    [TestMethod]
    public void MissingMindbodySettingsStopTheHostFromStarting()
    {
        var validator = new MindbodyOptionsValidator();
        Assert.IsTrue(validator.Validate(null, new MindbodyOptions()).Failed);
        Assert.IsTrue(validator.Validate(null, new MindbodyOptions { ApiKey = "k", SiteId = "1", Username = "u", Password = " " }).Failed);
        Assert.IsTrue(validator.Validate(null, new MindbodyOptions { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "not a url" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MindbodyOptions { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new MindbodyOptions { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "http://localhost:1234" }).Succeeded);
    }

    [TestMethod]
    public void TimesAreRenderedWithTheStudiosOffsetAtThatMoment()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        Assert.AreEqual("2026-12-07T09:00:00-08:00", SiteClock.Format(new DateTime(2026, 12, 7, 9, 0, 0), la));
        Assert.AreEqual("2027-07-07T09:00:00-07:00", SiteClock.Format(new DateTime(2027, 7, 7, 9, 0, 0), la));
    }
}
