using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the real Mindbody sandbox (no stubbing). Needs MINDBODY_API_KEY, MINDBODY_SITE_ID,
/// MINDBODY_USERNAME and MINDBODY_PASSWORD in the environment.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private const int AppointmentSessionTypeId = 23;   // a 30-minute appointment type of the sandbox site
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper(string name) => Client(ApiTokenHelper.GetUserToken(name));
    private static string NewShopperName() => $"studio.test.{Guid.NewGuid():N}@example.com";

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static object Registration(int locationId) => new
    {
        homeLocationId = locationId,
        addressLine1 = "1 Main St",
        city = "Austin",
        state = "TX",
        postalCode = "73301",
        birthDate = "1990-04-05",
        mobilePhone = "5125550100",
        referral = "Google",
    };

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await Client(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndSevenDaysWithOffsets()
    {
        var response = await Shopper(NewShopperName()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        var classes = body.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0, "the sandbox has classes in the coming week");
        foreach (var c in classes.EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").GetString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!, CultureInfo.InvariantCulture)
                          > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!, CultureInfo.InvariantCulture));
        }
        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
    }

    [TestMethod]
    public async Task ClassesRejectAnInvertedRange()
    {
        var response = await Shopper(NewShopperName()).GetAsync("api/studio/classes?from=2026-12-10&to=2026-12-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsCoverEveryDayOfALongRange()
    {
        var response = await Shopper(NewShopperName()).GetAsync($"api/studio/slots?sessionTypeId={AppointmentSessionTypeId}&from=2027-01-01&to=2027-04-30");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 120, "at least one slot on each of the 120 days");
        var first = slots[0];
        var start = DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!, CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(first.GetProperty("endTime").GetString()!, CultureInfo.InvariantCulture);
        Assert.AreEqual(TimeSpan.FromMinutes(30), end - start);
        Assert.IsTrue(IsoWithOffset.IsMatch(first.GetProperty("startTime").GetString()!));
        // the offset follows the studio's zone through the daylight-saving change
        Assert.AreNotEqual(DateTimeOffset.Parse(slots[0].GetProperty("startTime").GetString()!, CultureInfo.InvariantCulture).Offset,
            DateTimeOffset.Parse(slots[slots.GetArrayLength() - 1].GetProperty("startTime").GetString()!, CultureInfo.InvariantCulture).Offset);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper(NewShopperName()).GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task ClassBookingIsCreatedOnceRepeatsSucceedAndCancelsAreRepeatable()
    {
        var name = NewShopperName();
        var shopper = Shopper(name);
        var classes = (await Json(await shopper.GetAsync("api/studio/classes"))).GetProperty("classes");
        var cls = classes[classes.GetArrayLength() - 1];
        var classId = cls.GetProperty("id").GetInt32();
        var locationId = cls.GetProperty("locationId").GetInt32();

        // the first booking of a new shopper needs the registration details
        var missing = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId, registration = Registration(locationId) });
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));

        // the mobile app sends it again: same booking, still a success, no registration needed any more
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // someone else cannot cancel it
        var other = await Shopper(NewShopperName()).DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);

        // booking the same class again after the cancel works
        var rebook = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, rebook.StatusCode, await rebook.Content.ReadAsStringAsync());
        var rebookId = (await Json(rebook)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{rebookId}")).StatusCode);
    }

    [TestMethod]
    public async Task ConcurrentIdenticalClassBookingsAnswerTheSameBooking()
    {
        var name = NewShopperName();
        var shopper = Shopper(name);
        var classes = (await Json(await shopper.GetAsync("api/studio/classes"))).GetProperty("classes");
        var cls = classes[classes.GetArrayLength() - 2];
        var classId = cls.GetProperty("id").GetInt32();
        var registration = Registration(cls.GetProperty("locationId").GetInt32());

        var results = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId, registration }),
            Shopper(name).PostAsJsonAsync("api/studio/class-bookings", new { classId, registration }),
            Shopper(name).PostAsJsonAsync("api/studio/class-bookings", new { classId, registration }));
        long? id = null;
        foreach (var r in results)
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            var got = (await Json(r)).GetProperty("bookingId").GetInt64();
            id ??= got;
            Assert.AreEqual(id, got);
        }
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }

    [TestMethod]
    public async Task AppointmentBookingRepeatsAndCancels()
    {
        var name = NewShopperName();
        var shopper = Shopper(name);
        object registration = Registration(1);

        // find a start time a trainer is free at: try the grid of the coming days until a booking is accepted
        JsonElement? booking = null;
        string? startTime = null;
        var from = DateTime.UtcNow.Date.AddDays(1);
        var slotsResponse = await shopper.GetAsync($"api/studio/slots?sessionTypeId={AppointmentSessionTypeId}&from={from:yyyy-MM-dd}&to={from.AddDays(13):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, slotsResponse.StatusCode);
        var slots = (await Json(slotsResponse)).GetProperty("slots");
        var tries = 0;
        foreach (var slot in slots.EnumerateArray())
        {
            if (tries++ > 60) break;
            startTime = slot.GetProperty("startTime").GetString();
            var response = await shopper.PostAsJsonAsync("api/studio/appointment-bookings",
                new { sessionTypeId = AppointmentSessionTypeId, locationId = 1, startTime, registration });
            if (response.StatusCode == HttpStatusCode.OK) { booking = await Json(response); break; }
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        Assert.IsNotNull(booking, "no slot in the next two weeks could be booked");
        var bookingId = booking.Value.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(startTime, booking.Value.GetProperty("startTime").GetString());

        var again = await shopper.PostAsJsonAsync("api/studio/appointment-bookings",
            new { sessionTypeId = AppointmentSessionTypeId, locationId = 1, startTime });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        var cancel = await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode, await cancelAgain.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task AdminBooksAShopperIntoAnyClass()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        // a shopper that is not an eShop user is refused with a reason
        var unknown = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = NewShopperName(), classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        // the seeded demo shopper is placed in a class from the timetable, and the shopper can cancel it
        const string demo = "demouser-d7c625@microsoft.com";
        var classes = (await Json(await Shopper(demo).GetAsync("api/studio/classes"))).GetProperty("classes");
        var cls = classes[classes.GetArrayLength() / 2];
        var classId = cls.GetProperty("id").GetInt32();
        var placed = await admin.PostAsJsonAsync("api/studio/admin/class-bookings",
            new { shopper = demo, classId, registration = Registration(cls.GetProperty("locationId").GetInt32()) });
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var bookingId = (await Json(placed)).GetProperty("bookingId").GetInt64();
        var repeated = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = demo, classId });
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(bookingId, (await Json(repeated)).GetProperty("bookingId").GetInt64());
        Assert.AreEqual(HttpStatusCode.OK, (await Shopper(demo).DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // shoppers cannot use the staff route
        var forbidden = await Shopper(NewShopperName()).PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }
}
