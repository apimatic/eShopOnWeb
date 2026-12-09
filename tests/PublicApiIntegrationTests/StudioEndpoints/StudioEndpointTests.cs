using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Studio endpoints, run against the real Mindbody sandbox (credentials come from user-secrets / the
/// Mindbody__* environment variables; nothing is stubbed).
/// </summary>
[TestClass]
public class StudioEndpointTests
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => ClientFor(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static void AssertIsoWithOffset(string value)
    {
        // "2026-12-10T06:20:00-08:00" or "...Z": a date-time that carries its UTC offset
        Assert.IsTrue(DateTimeOffset.TryParse(value, out _), value);
        Assert.IsTrue(value.EndsWith("Z") || System.Text.RegularExpressions.Regex.IsMatch(value, @"[+-]\d\d:\d\d$"), value);
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndFollowingSevenDays()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            AssertIsoWithOffset(c.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(c.GetProperty("endTime").GetString()!);
        }
    }

    [TestMethod]
    public async Task ClassesRejectAnInvertedRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeEachDayWithOffsets()
    {
        // 2027-03-14 is the US spring-forward day: the offset changes, the listing must stay correct.
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-14");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var s in slots)
        {
            AssertIsoWithOffset(s.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(s.GetProperty("endTime").GetString()!);
        }
        var first = DateTimeOffset.Parse(slots[0].GetProperty("startTime").GetString()!);
        var last = DateTimeOffset.Parse(slots[^1].GetProperty("startTime").GetString()!);
        Assert.AreNotEqual(first.Offset, last.Offset);
    }

    [TestMethod]
    public async Task SlotsRejectAnUnknownSessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=999999&from=2027-01-01&to=2027-01-02");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
        Assert.IsTrue(doc.RootElement.GetProperty("trainers")[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task FirstBookingWithoutClientDetailsIsRefusedWithAReason()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity);
        Assert.IsTrue((await response.Content.ReadAsStringAsync()).Contains("Message"));
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesOrUnknownBookingIsNotFound()
    {
        var id = Guid.NewGuid();
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingForAnUnregisteredShopperIsRefused()
    {
        var response = await Admin().PostAsJsonAsync("api/studio/admin/class-bookings",
            new { shopperUsername = "nobody-" + Guid.NewGuid().ToString("N") + "@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await Shopper().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopperUsername = "x", classId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task ABookingIsMadeOnceEvenWhenTheAppRetriesAndCanBeCancelled()
    {
        var shopper = Shopper();
        var list = await shopper.GetFromJsonAsync<JsonElement>("api/studio/classes?from=" +
            DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3).ToString("yyyy-MM-dd") + "&to=" +
            DateOnly.FromDateTime(DateTime.UtcNow).AddDays(6).ToString("yyyy-MM-dd"));
        var cls = list.GetProperty("classes").EnumerateArray().First(c => c.GetProperty("spotsLeft").GetInt32() > 2);
        var classId = cls.GetProperty("id").GetInt32();

        var body = new
        {
            classId,
            homeLocationId = 1,
            addressLine1 = "1 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            birthDate = "1990-05-17",
            mobilePhone = "8055550123",
            referralSource = "Google",
        };

        // the app retries a request it got no answer to: both arrive together
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => shopper.PostAsJsonAsync("api/studio/class-bookings", body)));
        Assert.IsTrue(results.All(r => r.StatusCode == HttpStatusCode.OK), string.Join(",", results.Select(r => r.StatusCode)));
        var ids = await Task.WhenAll(results.Select(async r => (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetGuid()));
        Assert.AreEqual(1, ids.Distinct().Count());

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.NoContent, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var again = await shopper.DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.NoContent, again.StatusCode, await again.Content.ReadAsStringAsync());
    }
}

[TestClass]
public class StudioTimeTests
{
    private static readonly TimeZoneInfo La = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void WallClockIsTheSameWhateverZoneTheServerRunsIn()
    {
        // the SDK parses an offset-less time in the machine's zone; the wall clock must survive that
        var parsed = DateTimeOffset.Parse("2026-12-11T07:00:00");
        Assert.AreEqual(new DateTime(2026, 12, 11, 7, 0, 0), StudioTime.Wall(parsed));
    }

    [TestMethod]
    public void AnchorUsesTheOffsetInForceThatDay()
    {
        var t = new StudioTime(La);
        Assert.AreEqual(TimeSpan.FromHours(-8), t.Anchor(new DateTime(2026, 12, 11, 7, 0, 0))!.Value.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), t.Anchor(new DateTime(2026, 7, 11, 7, 0, 0))!.Value.Offset);
    }

    [TestMethod]
    public void ATimeInTheSpringForwardGapDoesNotExist()
    {
        Assert.IsNull(new StudioTime(La).Anchor(new DateTime(2026, 3, 8, 2, 30, 0)));
    }

    [TestMethod]
    public void AnAmbiguousFallBackTimeTakesTheEarlierOffset()
    {
        Assert.AreEqual(TimeSpan.FromHours(-7), new StudioTime(La).Anchor(new DateTime(2026, 11, 1, 1, 30, 0))!.Value.Offset);
    }

    [TestMethod]
    public void SlotsSkipTimesThatDoNotExistAndKeepElapsedLength()
    {
        var times = new[] { TimeSpan.FromHours(1), TimeSpan.FromHours(2.5), TimeSpan.FromHours(3) };
        var slots = StudioRules.ExpandSlots(new StudioTime(La), new DateOnly(2026, 3, 8), new DateOnly(2026, 3, 8), times, TimeSpan.FromHours(1)).ToList();
        Assert.AreEqual(2, slots.Count);                       // 02:30 does not exist that day
        Assert.AreEqual(TimeSpan.FromHours(-8), slots[0].StartTime.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), slots[0].EndTime.Offset);   // 01:00 -08:00 + 1 h = 03:00 -07:00
        Assert.AreEqual(TimeSpan.FromHours(-7), slots[1].StartTime.Offset);
    }

    [TestMethod]
    public void TimesOfDayAreParsedAndDeduplicated()
    {
        var parsed = StudioRules.ParseTimesOfDay(new[] { "06:30:00", "06:00:00", "06:30:00", "junk" });
        CollectionAssert.AreEqual(new[] { TimeSpan.FromHours(6), TimeSpan.FromHours(6.5) }, parsed.ToArray());
    }
}
