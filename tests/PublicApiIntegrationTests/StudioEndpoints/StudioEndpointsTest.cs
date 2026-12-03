using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the Mindbody sandbox (credentials come from the Mindbody: configuration section, i.e. user-secrets).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private const string Profile =
        """{"addressLine1":"1 Test St","city":"San Luis Obispo","state":"CA","postalCode":"93401","birthDate":"1990-05-01","mobilePhone":"8055551234","referredBy":"Google","homeLocationId":1}""";

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient User() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    [TestMethod]
    public async Task StudioRoutesNeedAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await User().GetAsync("api/studio/admin/trainers")).StatusCode);
        var body = new StringContent("""{"shopper":"x","classId":1}""", System.Text.Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await User().PostAsync("api/studio/admin/class-bookings", body)).StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDays_WithOffsets()
    {
        var response = await User().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var root = Json(await response.Content.ReadAsStringAsync());
        var classes = root.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next week");
        foreach (var c in classes)
        {
            var start = DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!);
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$|Z$"));
            Assert.IsTrue(end > start);
            Assert.IsFalse(c.TryGetProperty("clients", out _), "who else is booked is never shown to shoppers");
        }
    }

    [TestMethod]
    public async Task ClassesRejectAReversedRange()
    {
        var response = await User().GetAsync("api/studio/classes?from=2030-02-01&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOfEachDay_WithOffsets()
    {
        var response = await User().GetAsync("api/studio/slots?sessionTypeId=200&from=2030-06-03&to=2030-06-04");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = Json(await response.Content.ReadAsStringAsync()).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).Date).Distinct().ToList();
        Assert.AreEqual(2, days.Count);
        // June is daylight time in the studio's zone: the offset is the one at that instant, not a fixed one
        StringAssert.EndsWith(slots[0].GetProperty("startTime").GetString()!, "-07:00");
    }

    [TestMethod]
    public async Task SlotsRejectAnUnknownSessionType()
    {
        var response = await User().GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-06-03&to=2030-06-04");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersCarryContactDetailsForAdministrators()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = Json(await response.Content.ReadAsStringAsync()).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 100, "all pages are read, not just the first");
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task TheSameBookingSentManyTimesAtOnceGetsTheSameAnswer_AndCancelIsRepeatable()
    {
        var classId = await FirstClassIdAsync();
        var client = User();
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            var r = await client.PostAsync("api/studio/class-bookings", Body($$"""{"classId":{{classId}},"profile":{{Profile}}}"""));
            return (r.StatusCode, Text: await r.Content.ReadAsStringAsync());
        }));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.Created), string.Join(" | ", responses.Select(r => r.Text)));
        var ids = responses.Select(r => Json(r.Text).GetProperty("bookingId").GetString()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count, "one booking, however many identical requests");

        // another shopper cannot cancel it: not found, not forbidden
        var other = await Admin().DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var first = await client.DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        var again = await client.DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, "a repeated cancel is a success, not a failure");
    }

    private static StringContent Body(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<int> FirstClassIdAsync()
    {
        var today = DateTime.UtcNow.Date;
        var root = Json(await User().GetStringAsync($"api/studio/classes?from={today.AddDays(2):yyyy-MM-dd}&to={today.AddDays(6):yyyy-MM-dd}"));
        var c = root.GetProperty("classes").EnumerateArray().First(x => x.GetProperty("spotsLeft").GetInt32() > 2);
        return c.GetProperty("id").GetInt32();
    }
}
