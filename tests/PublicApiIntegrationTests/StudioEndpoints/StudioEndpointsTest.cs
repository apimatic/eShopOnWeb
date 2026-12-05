using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Requests.AppointmentApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests talk to the real Mindbody sandbox through the real SDK (credentials come from the "Mindbody"
/// configuration section, i.e. user-secrets); nothing is stubbed. They only run against a sandbox site.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}([+-]\d{2}:\d{2})$");

    // Facts of the Mindbody sandbox site (the sandbox): an appointment type with trainer availability at location 2.
    private const int AppointmentTypeId = 23;
    private const int ClassTypeSessionId = 9;

    private static HttpClient As(string user, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetToken(user, roles));
        return client;
    }

    private static string NewShopper() => $"studio-test-{Guid.NewGuid():N}"[..24] + "@example.com";

    private static object FirstBookingDetails(object? extra = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["homeLocationId"] = 1,
            ["streetAddress"] = "4051 S Broad St",
            ["city"] = "San Luis Obispo",
            ["state"] = "CA",
            ["postalCode"] = "93401",
            ["birthDate"] = "1990-04-15",
            ["mobilePhone"] = "8055550100",
            ["referral"] = "Google",
            ["firstName"] = "Test",
            ["lastName"] = "Shopper",
        };
        foreach (var p in extra?.GetType().GetProperties() ?? [])
            d[p.Name[..1].ToLowerInvariant() + p.Name[1..]] = p.GetValue(extra);
        return d;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<JsonElement[]> NextClasses(HttpClient client)
    {
        var response = await client.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).EnumerateArray().ToArray();
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7Days_WithOffsetTimes()
    {
        var classes = await NextClasses(As(NewShopper()));
        Assert.IsTrue(classes.Length > 0, "the sandbox timetable should have upcoming classes");

        DateTimeOffset previous = DateTimeOffset.MinValue;
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            var s = DateTimeOffset.Parse(start);
            Assert.IsTrue(s < DateTimeOffset.Parse(end));
            Assert.IsTrue(s >= previous, "classes are in time order");
            Assert.IsTrue(s > DateTimeOffset.UtcNow, "classes that already started cannot be attended");
            previous = s;
        }

        // 8 calendar days at most: today and the following 7.
        Assert.IsTrue(previous < DateTimeOffset.UtcNow.AddDays(9));
    }

    [TestMethod]
    public async Task ClassesRejectABackwardsRangeWithAReason()
    {
        var response = await As(NewShopper()).GetAsync("/api/studio/classes?from=2030-02-10&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(response)).GetProperty("reason").GetString()));
    }

    [TestMethod]
    public async Task SlotsListEachDaysStartTimes_WithOffsets()
    {
        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(4).ToString("yyyy-MM-dd");
        var response = await As(NewShopper()).GetAsync($"/api/studio/slots?sessionTypeId={AppointmentTypeId}&from={from}&to={to}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await Json(response)).EnumerateArray().ToArray();
        Assert.IsTrue(slots.Length >= 3);
        foreach (var s in slots)
        {
            var start = s.GetProperty("startTime").GetString()!;
            var end = s.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start) && IsoWithOffset.IsMatch(end));
            Assert.AreEqual(TimeSpan.FromMinutes(30), DateTimeOffset.Parse(end) - DateTimeOffset.Parse(start));
        }

        Assert.IsTrue(slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count() >= 3, "every day of the range has times");
    }

    [TestMethod]
    public async Task SlotsRefuseASessionTypeThatIsNotOneToOne()
    {
        var response = await As(NewShopper()).GetAsync($"/api/studio/slots?sessionTypeId={ClassTypeSessionId}&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await As(NewShopper()).GetAsync("/api/studio/admin/trainers")).StatusCode);

        var response = await As("admin@example.com", "Administrators").GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var trainers = (await Json(response)).EnumerateArray().ToArray();
        Assert.IsTrue(trainers.Length > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _) && trainers[0].TryGetProperty("mobilePhone", out _) && trainers[0].TryGetProperty("homePhone", out _));
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var classes = await NextClasses(As(NewShopper()));
        var id = classes[0].GetProperty("id").GetInt32();
        var response = await As(NewShopper()).PostAsJsonAsync("/api/studio/class-bookings", new { classId = id });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains((await Json(response)).GetProperty("reason").GetString(), "streetAddress");
    }

    [TestMethod]
    public async Task ClassBooking_RetryIsASuccessWithTheSameBooking_ThenCancelBelongsToTheShopper()
    {
        var shopper = NewShopper();
        var client = As(shopper);
        var open = (await NextClasses(client)).First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2);
        var id = open.GetProperty("id").GetInt32();

        var first = await client.PostAsJsonAsync("/api/studio/class-bookings", FirstBookingDetails(new { ClassId = id }));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var bookingId = (await Json(first)).GetProperty("bookingId").GetInt64();

        // The app sends the request again when it gets no answer: still a success, still the same booking.
        var again = await client.PostAsJsonAsync("/api/studio/class-bookings", new { classId = id });
        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // Somebody else's booking is not theirs to cancel.
        var stranger = await As(NewShopper()).DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);

        var cancel = await client.DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await client.DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);

        // And the place can be booked again afterwards.
        var rebook = await client.PostAsJsonAsync("/api/studio/class-bookings", new { classId = id });
        Assert.AreEqual(HttpStatusCode.Created, rebook.StatusCode, await rebook.Content.ReadAsStringAsync());
        await client.DeleteAsync($"/api/studio/class-bookings/{(await Json(rebook)).GetProperty("bookingId").GetInt64()}");
    }

    [TestMethod]
    public async Task ConcurrentIdenticalBookingsMakeOneBooking()
    {
        var client = As(NewShopper());
        var open = (await NextClasses(client)).Last(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2);
        var body = FirstBookingDetails(new { ClassId = open.GetProperty("id").GetInt32() });

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsJsonAsync("/api/studio/class-bookings", body)));
        foreach (var r in responses)
            Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var ids = new HashSet<long>();
        foreach (var r in responses) ids.Add((await Json(r)).GetProperty("bookingId").GetInt64());
        Assert.AreEqual(1, ids.Count);
        await client.DeleteAsync($"/api/studio/class-bookings/{ids.Single()}");
    }

    [TestMethod]
    public async Task OperatorBooksAShopperIntoAClass()
    {
        var shopper = NewShopper();
        var shopperClient = As(shopper);
        var admin = As("admin@example.com", "Administrators");
        var id = (await NextClasses(admin)).First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2).GetProperty("id").GetInt32();

        // Unknown shopper: 404.
        var unknown = await admin.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "nobody-" + shopper, classId = id });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        // Non-administrators may not.
        var denied = await shopperClient.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper, classId = id });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        // The shopper becomes a client with a first booking of their own, then the operator books them elsewhere.
        var own = await shopperClient.PostAsJsonAsync("/api/studio/class-bookings", FirstBookingDetails(new { ClassId = id }));
        Assert.AreEqual(HttpStatusCode.Created, own.StatusCode, await own.Content.ReadAsStringAsync());
        var other = (await NextClasses(admin)).First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2 && c.GetProperty("id").GetInt32() != id).GetProperty("id").GetInt32();
        var placed = await admin.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper, classId = other });
        Assert.AreEqual(HttpStatusCode.Created, placed.StatusCode, await placed.Content.ReadAsStringAsync());

        await shopperClient.DeleteAsync($"/api/studio/class-bookings/{(await Json(own)).GetProperty("bookingId").GetInt64()}");
        await shopperClient.DeleteAsync($"/api/studio/class-bookings/{(await Json(placed)).GetProperty("bookingId").GetInt64()}");
    }

    [TestMethod]
    public async Task AppointmentBooking_AndCancel()
    {
        var gateway = ProgramTest.Services.GetRequiredService<MindbodyGateway>();
        var clock = ProgramTest.Services.GetRequiredService<SiteClock>();
        var zone = await clock.ZoneAsync(default);
        var today = await clock.TodayAsync(default);

        var items = await gateway.CallAsync((auth, t) => gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = gateway.SiteId,
            Authorization = auth,
            RequestSessionTypeIds = [AppointmentTypeId],
            RequestStartDate = SiteClock.DateParam(today.AddDays(2), zone),
            RequestEndDate = SiteClock.DateParam(today.AddDays(9), zone),
        }, cancellationToken: t), false, default);

        var shopper = NewShopper();
        var client = As(shopper);
        var response = await client.GetAsync($"/api/studio/slots?sessionTypeId={AppointmentTypeId}&from={today.AddDays(2):yyyy-MM-dd}&to={today.AddDays(9):yyyy-MM-dd}");
        var slots = (await Json(response)).EnumerateArray().Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)).ToList();

        // A random free slot, so reruns do not meet the booking an earlier run left behind.
        var candidates = items.Availabilities!
            .Select(a => (A: a, Slot: slots.FirstOrDefault(s => s >= SiteClock.FromLocal(a.StartDateTime!.Value, zone) && s <= SiteClock.FromLocal(a.BookableEndDateTime!.Value, zone))))
            .Where(x => x.Slot != default).ToList();
        // The studio itself may still refuse a trainer who is listed as bookable (e.g. not performing this service):
        // that comes back as a 4xx with its reason, so try other offered times until one is accepted.
        HttpResponseMessage? booked = null;
        object body = default!;
        (Microsoft.eShopWeb.PublicApi.Studio.StudioService? _, MindbodyPublicApi.Models.Availability A, DateTimeOffset Slot) pick = default;
        var tried = new List<string>();
        foreach (var candidate in candidates.OrderBy(_ => Random.Shared.Next()).Take(8))
        {
            body = FirstBookingDetails(new
            {
                SessionTypeId = AppointmentTypeId,
                StaffId = candidate.A.Staff!.Id,
                LocationId = candidate.A.Location!.Id,
                StartTime = candidate.Slot.ToString("yyyy-MM-dd'T'HH:mm:sszzz"),
            });

            // A time that is not one of the offered start times is refused with a reason.
            var refused = await client.PostAsJsonAsync("/api/studio/appointment-bookings", FirstBookingDetails(new
            {
                SessionTypeId = AppointmentTypeId, StaffId = candidate.A.Staff.Id, LocationId = candidate.A.Location.Id,
                StartTime = candidate.Slot.AddMinutes(7).ToString("yyyy-MM-dd'T'HH:mm:sszzz"),
            }));
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);

            booked = await client.PostAsJsonAsync("/api/studio/appointment-bookings", body);
            if (booked.StatusCode == HttpStatusCode.Created)
            {
                pick = (null, candidate.A, candidate.Slot);
                break;
            }

            tried.Add(await booked.Content.ReadAsStringAsync());
        }

        Assert.IsNotNull(booked);
        Assert.AreEqual(HttpStatusCode.Created, booked.StatusCode, string.Join(" | ", tried));
        var json = await Json(booked);
        var bookingId = json.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(pick.Slot, DateTimeOffset.Parse(json.GetProperty("startTime").GetString()!));

        // What the studio holds is the very time that was booked (the studio reads wall-clock times in its own zone).
        var held = await gateway.CallAsync((auth, t) => gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = gateway.SiteId,
            Authorization = auth,
            RequestAppointmentIds = [(int)bookingId],
            RequestStartDate = SiteClock.DateParam(DateOnly.FromDateTime(pick.Slot.DateTime).AddDays(-1), zone),
            RequestEndDate = SiteClock.DateParam(DateOnly.FromDateTime(pick.Slot.DateTime).AddDays(1), zone),
        }, cancellationToken: t), false, default);
        var appointment = held.Appointments!.Single(a => a.Id == bookingId);
        Assert.AreEqual(pick.Slot, SiteClock.FromLocal(appointment.StartDateTime!.Value, zone));

        var again = await client.PostAsJsonAsync("/api/studio/appointment-bookings", body);
        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        var cancel = await client.DeleteAsync($"/api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"/api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }
}
