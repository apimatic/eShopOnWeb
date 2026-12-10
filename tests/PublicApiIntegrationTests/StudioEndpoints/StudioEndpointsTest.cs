using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox (credentials come from the Mindbody: configuration, which the
/// test host takes from the MINDBODY_* environment variables). Nothing here stubs Mindbody.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // Every time the app gets carries its UTC offset.
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$");

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimesAndNoStaffContactData()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);

        using var doc = JsonDocument.Parse(body);
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has upcoming classes");
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.ToString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!), c.ToString());
            Assert.IsFalse(c.TryGetProperty("email", out _));
        }

        // default range: today and the following 7 days
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
    }

    [TestMethod]
    public async Task RejectsAnInvertedRangeWithAReason()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-02-10&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task ListsSessionTimesAcrossManyDays()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        // 272 is an appointment session type of the sandbox that has a start-time grid
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=272&from=2030-03-04&to=2030-03-06");
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);

        using var doc = JsonDocument.Parse(body);
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        CollectionAssert.AreEqual(new[] { "2030-03-04", "2030-03-05", "2030-03-06" }, days);
        Assert.IsTrue(slots.All(s => IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!)));
    }

    [TestMethod]
    public async Task UnknownSessionTypeIsRefusedWith404()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-03-04&to=2030-03-04");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        var body = await admin.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode, body);
        using var doc = JsonDocument.Parse(body);
        // more than one page of staff: every page is read
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 100);
        Assert.IsTrue(doc.RootElement.GetProperty("isComplete").GetBoolean());
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync(
            "api/studio/admin/class-bookings", new { shopper = "x@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync(
            "api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "homeLocationId");
    }

    [TestMethod]
    public async Task BookingTwiceAndCancellingTwiceAreBothSuccesses()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var classes = await client.GetFromJsonAsync<JsonElement>("api/studio/classes?from=2030-01-01&to=2030-01-01");
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3).ToString("yyyy-MM-dd");
        var listing = await client.GetFromJsonAsync<JsonElement>($"api/studio/classes?from={tomorrow}&to={tomorrow}");
        var target = listing.GetProperty("classes").EnumerateArray().FirstOrDefault(c => c.GetProperty("spotsLeft").GetInt32() > 5);
        if (target.ValueKind != JsonValueKind.Object)
        {
            Assert.Inconclusive("no class with free places on " + tomorrow);
        }

        var details = new
        {
            classId = target.GetProperty("id").GetInt32(),
            startTime = target.GetProperty("startTime").GetString(),
            homeLocationId = 1,
            streetAddress = "1 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-05-17",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };

        // two simultaneous first requests: one studio client, one booking
        var results = await Task.WhenAll(
            client.PostAsJsonAsync("api/studio/class-bookings", details),
            client.PostAsJsonAsync("api/studio/class-bookings", details));
        foreach (var r in results)
        {
            var text = await r.Content.ReadAsStringAsync();
            Assert.IsTrue(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.ServiceUnavailable, text);
        }

        var first = await client.PostAsJsonAsync("api/studio/class-bookings", details);
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, firstBody);
        var booking = JsonDocument.Parse(firstBody).RootElement;
        var id = booking.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));

        var again = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = details.classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(id, JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetInt64());

        // somebody else's cancel is "not found"
        var stranger = await Client(ApiTokenHelper.GetAdminUserToken()).DeleteAsync($"api/studio/class-bookings/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);

        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.IsNotNull(classes);
    }
}
