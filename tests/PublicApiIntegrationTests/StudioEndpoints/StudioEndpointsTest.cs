using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the Mindbody sandbox: the credentials come from the Mindbody: configuration section
/// (user-secrets or environment), never from this repository.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ShopperClient()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient AdminClient()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }

    private static object FirstBookingDetails(object? extra = null) => new
    {
        homeLocationId = 1,
        streetAddress = "4051 S Broad St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-04-12",
        mobilePhone = "8055550123",
        referredBy = "Google",
    };

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static void AssertIsoWithOffset(string value)
    {
        StringAssert.Matches(value, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$"));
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
        var response = await ShopperClient().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var from = DateTime.UtcNow.Date.AddDays(1).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.Date.AddDays(3).ToString("yyyy-MM-dd");
        var body = await ReadAsync(await ShopperClient().GetAsync($"api/studio/classes?from={from}&to={to}"));
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes");
        foreach (var c in classes)
        {
            AssertIsoWithOffset(c.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(c.GetProperty("endTime").GetDateTimeOffset() > c.GetProperty("startTime").GetDateTimeOffset());
        }
    }

    [TestMethod]
    public async Task DefaultClassRangeIsTodayPlusSevenDays()
    {
        var body = await ReadAsync(await ShopperClient().GetAsync("api/studio/classes"));
        var latest = DateTimeOffset.UtcNow.AddDays(9);
        foreach (var c in body.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(c.GetProperty("startTime").GetDateTimeOffset() < latest);
        }
    }

    [TestMethod]
    public async Task ListsSessionTimesForEachDay()
    {
        var from = DateTime.UtcNow.Date.AddDays(2);
        var to = from.AddDays(1);
        var body = await ReadAsync(await ShopperClient().GetAsync($"api/studio/slots?sessionTypeId=23&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}"));
        var slots = body.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        Assert.AreEqual(2, slots.Select(s => s.GetProperty("date").GetString()).Distinct().Count());
        foreach (var s in slots)
        {
            AssertIsoWithOffset(s.GetProperty("startTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(30), s.GetProperty("endTime").GetDateTimeOffset() - s.GetProperty("startTime").GetDateTimeOffset());
        }
    }

    [TestMethod]
    public async Task SessionTimesRejectNonAppointmentType()
    {
        var response = await ShopperClient().GetAsync("api/studio/slots?sessionTypeId=9&from=2030-01-01&to=2030-01-02");
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task AdministratorSeesEveryTrainerAcrossPages()
    {
        var body = await ReadAsync(await AdminClient().GetAsync("api/studio/admin/trainers?includeInactive=true"));
        var trainers = body.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 100, "more than the first page of 100");
        Assert.IsFalse(body.GetProperty("isPartial").GetBoolean());
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task FirstBookingWithoutProfileDetailsIsRefusedWithAReason()
    {
        // the admin account has no studio profile yet and gives no details
        var classes = await ReadAsync(await ShopperClient().GetAsync("api/studio/classes"));
        var classId = classes.GetProperty("classes")[0].GetProperty("id").GetInt32();
        var response = await AdminClient().PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "streetAddress");
    }

    [TestMethod]
    public async Task ClassBookingIsIdempotentAndCancellable()
    {
        var shopper = ShopperClient();
        var from = DateTime.UtcNow.Date.AddDays(2).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.Date.AddDays(6).ToString("yyyy-MM-dd");
        var classes = await ReadAsync(await shopper.GetAsync($"api/studio/classes?from={from}&to={to}"));
        var candidate = classes.GetProperty("classes").EnumerateArray().First(c => c.GetProperty("spotsLeft").ValueKind != JsonValueKind.Number || c.GetProperty("spotsLeft").GetInt32() > 2);
        var classId = candidate.GetProperty("id").GetInt32();

        var d = FirstBookingDetails();
        var payload = new
        {
            classId,
            homeLocationId = 1,
            streetAddress = "4051 S Broad St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-04-12",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };

        // two racing requests, then a retry: one booking, three successes
        var racing = await Task.WhenAll(shopper.PostAsJsonAsync("api/studio/class-bookings", payload), shopper.PostAsJsonAsync("api/studio/class-bookings", payload));
        var first = await ReadAsync(racing[0]);
        var second = await ReadAsync(racing[1]);
        var retry = await ReadAsync(await shopper.PostAsJsonAsync("api/studio/class-bookings", payload));
        var bookingId = first.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(bookingId, second.GetProperty("bookingId").GetInt64());
        Assert.AreEqual(bookingId, retry.GetProperty("bookingId").GetInt64());
        AssertIsoWithOffset(first.GetProperty("startTime").GetString()!);
        Assert.AreEqual(candidate.GetProperty("startTime").GetDateTimeOffset(), first.GetProperty("startTime").GetDateTimeOffset());

        // somebody else's booking is not theirs to cancel
        var other = await AdminClient().DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.IsTrue((int)other.StatusCode is >= 400 and < 500);

        // cancel, and cancel again (the app retries): both succeed
        await ReadAsync(await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}"));
        await ReadAsync(await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}"));

        // the front desk can place the shopper in the class again
        var admin = await ReadAsync(await AdminClient().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "demouser-74bffe@microsoft.com", classId }));
        var adminBookingId = admin.GetProperty("bookingId").GetInt64();
        await ReadAsync(await shopper.DeleteAsync($"api/studio/class-bookings/{adminBookingId}"));
    }

    [TestMethod]
    public async Task AppointmentBookingAndCancel()
    {
        var shopper = ShopperClient();
        // availability of the sandbox's session type 23 (Nutrition Consultation)
        // the sandbox offers Mondays; pick one a week or so out, at 09:00 studio time
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var day = DateTime.UtcNow.Date.AddDays(8);
        while (day.DayOfWeek != DayOfWeek.Monday)
        {
            day = day.AddDays(1);
        }

        var wall = DateTime.SpecifyKind(day.AddHours(9), DateTimeKind.Unspecified);
        var start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
        var payload = new
        {
            sessionTypeId = 23,
            locationId = 1,
            staffId = 100000061L,
            startTime = start,
            homeLocationId = 1,
            streetAddress = "4051 S Broad St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-04-12",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };

        var response = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", payload);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.IsSuccessStatusCode, text);
        var booking = JsonDocument.Parse(text).RootElement;
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(start, booking.GetProperty("startTime").GetDateTimeOffset());

        var retry = await ReadAsync(await shopper.PostAsJsonAsync("api/studio/appointment-bookings", payload));
        Assert.AreEqual(bookingId, retry.GetProperty("bookingId").GetInt64());

        await ReadAsync(await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}"));
        await ReadAsync(await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}"));
    }
}
