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

/// <summary>
/// Runs against the Mindbody sandbox (credentials from the MINDBODY_* environment variables); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset =
        new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}([+-]\d{2}:\d{2}|Z)$");

    // "Nutrition Consultation": a one-to-one session type of the sandbox site.
    private const int SessionTypeId = 23;

    private static HttpClient ClientFor(string userName, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetToken(userName, roles));
        return client;
    }

    private static string NewShopper() => $"studio-test-{Guid.NewGuid().ToString("N")[..10]}@example.com";

    private static object Details(int classId) => new
    {
        classId,
        homeLocationId = 1,
        addressLine1 = "1 Main Street",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        birthDate = "1990-04-12",
        mobilePhone = "8055550123",
        referredBy = "Google",
    };

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<int> BookableClassIdAsync(HttpClient client)
    {
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await JsonOf(response)).GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0, "the sandbox timetable has upcoming classes");
        return classes.EnumerateArray().Select(c => c.GetProperty("id").GetInt32()).Last();
    }

    [TestMethod]
    public async Task ClassesCarryStartAndEndWithOffsets()
    {
        var response = await ClientFor(NewShopper()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await JsonOf(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").GetString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDays()
    {
        var response = await ClientFor(NewShopper()).GetAsync("api/studio/classes");
        var body = await JsonOf(response);
        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
    }

    [TestMethod]
    public async Task ClassesRejectABadRange()
    {
        var client = ClientFor(NewShopper());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=nonsense")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01")).StatusCode);
    }

    [TestMethod]
    public async Task StudioEndpointsRequireSignIn()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRange()
    {
        var from = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        var to = from.AddDays(2);
        var response = await ClientFor(NewShopper())
            .GetAsync($"api/studio/slots?sessionTypeId={SessionTypeId}&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await JsonOf(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        Assert.AreEqual(3, days.Count);
        foreach (var s in slots)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task SlotsRejectAnUnknownSessionType()
    {
        var response = await ClientFor(NewShopper()).GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ABookingIsMadeOnceAnsweredAgainAndCancelledByItsOwner()
    {
        var shopper = NewShopper();
        var client = ClientFor(shopper);
        var classId = await BookableClassIdAsync(client);

        var first = await client.PostAsJsonAsync("api/studio/class-bookings", Details(classId));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await JsonOf(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));

        // the app sends the request again when it gets no answer: it is answered with the same booking
        var again = await client.PostAsJsonAsync("api/studio/class-bookings", Details(classId));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await JsonOf(again)).GetProperty("bookingId").GetInt64());

        // someone else cannot cancel it
        var other = ClientFor(NewShopper());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        // and a cancellation sent again succeeds too
        var cancelAgain = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode, await cancelAgain.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task AFirstBookingNeedsTheNewClientDetails()
    {
        var client = ClientFor(NewShopper());
        var classId = await BookableClassIdAsync(client);
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AppointmentIsBookedAndCancelled()
    {
        var shopper = NewShopper();
        var client = ClientFor(shopper);
        var from = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);

        // pick a time a trainer is really free: the booking must be one Mindbody offers
        var slots = (await JsonOf(await client.GetAsync(
            $"api/studio/slots?sessionTypeId={SessionTypeId}&from={from:yyyy-MM-dd}&to={from.AddDays(4):yyyy-MM-dd}"))).GetProperty("slots");
        HttpResponseMessage? booked = null;
        foreach (var slot in slots.EnumerateArray().Take(60))
        {
            var response = await client.PostAsJsonAsync("api/studio/appointment-bookings", new
            {
                sessionTypeId = SessionTypeId,
                startTime = slot.GetProperty("startTime").GetString(),
                homeLocationId = 1,
                addressLine1 = "1 Main Street",
                city = "San Luis Obispo",
                state = "CA",
                postalCode = "93401",
                birthDate = "1990-04-12",
                mobilePhone = "8055550123",
                referredBy = "Google",
            });
            if (response.StatusCode == HttpStatusCode.OK) { booked = response; break; }
            // a time nobody can serve is refused with a reason (the sandbox schedule is shared and busy)
            Assert.IsTrue(response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        }
        Assert.IsNotNull(booked, "some offered time can be booked");
        var bookingId = (await JsonOf(booked)).GetProperty("bookingId").GetInt64();

        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsAndComeWithTheirContactDetails()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ClientFor(NewShopper()).GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await ClientFor("admin-f1bc5b@microsoft.com", "Administrators").GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonOf(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
        foreach (var name in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), name);
    }

    [TestMethod]
    public async Task AnOperatorPlacesAShopperInAClass()
    {
        var shopper = NewShopper();
        var shopperClient = ClientFor(shopper);
        var classId = await BookableClassIdAsync(shopperClient);
        var admin = ClientFor("admin-f1bc5b@microsoft.com", "Administrators");

        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopperClient.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper, classId })).StatusCode);

        var body = new
        {
            shopper,
            classId,
            homeLocationId = 1,
            addressLine1 = "1 Main Street",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            birthDate = "1990-04-12",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };
        var response = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var bookingId = (await JsonOf(response)).GetProperty("bookingId").GetInt64();

        // the shopper owns the booking the operator made, and can cancel it
        Assert.AreEqual(HttpStatusCode.OK, (await shopperClient.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task ARepeatedBookingIsOneBookingEvenWhenSentAtTheSameTime()
    {
        var client = ClientFor(NewShopper());
        var classId = await BookableClassIdAsync(client);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => client.PostAsJsonAsync("api/studio/class-bookings", Details(classId))));
        foreach (var r in responses) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var ids = (await Task.WhenAll(responses.Select(JsonOf))).Select(b => b.GetProperty("bookingId").GetInt64()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/class-bookings/{ids[0]}")).StatusCode);
    }

    [TestMethod]
    public async Task ABookingTheStudioAlreadyHasIsAnsweredWithThatBooking()
    {
        // The second host has no record of the first one's work (as after a restart): the studio refuses to create the
        // client and to book the class again, and the app answers with what the studio already holds.
        var shopper = NewShopper();
        var client = ClientFor(shopper);
        var classId = await BookableClassIdAsync(client);
        var first = await client.PostAsJsonAsync("api/studio/class-bookings", Details(classId));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var bookingId = (await JsonOf(first)).GetProperty("bookingId").GetInt64();

        var fresh = ProgramTest.NewIsolatedClient();
        fresh.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
        var again = await fresh.PostAsJsonAsync("api/studio/class-bookings", Details(classId));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await JsonOf(again)).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.OK, (await fresh.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task TheBaseUrlSettingIsUsedVerbatim()
    {
        // nothing listens there: if the override were ignored the public API would answer
        var client = ProgramTest.NewIsolatedClient("http://127.0.0.1:9");
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetToken(NewShopper()));
        var response = await client.GetAsync("api/studio/classes");
        Assert.IsTrue((int)response.StatusCode is >= 500 and < 600, response.StatusCode.ToString());
    }
}
