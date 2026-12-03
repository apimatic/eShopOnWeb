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
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox through the app (nothing is stubbed). The sandbox credentials
/// come from the Mindbody configuration section (user-secrets or environment); nothing is kept here.
/// Each run books with a shopper of its own and cancels what it books.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // An appointment session type of the sandbox site ("60 Min 1on1").
    private const int SandboxSessionTypeId = 200;
    private static readonly Regex OffsetSuffix = new(@"(Z|[+-]\d\d:\d\d)$");

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.Timeout = TimeSpan.FromMinutes(3);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient NewShopper(out string username)
    {
        username = $"studiotest-{Guid.NewGuid():N}@example.test";
        return ClientFor(ApiTokenHelper.GetUserToken(username));
    }

    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static object FirstBookingDetails(object? extra = null) => new
    {
        homeLocationId = 1,
        firstName = "Studio",
        lastName = "Tester" + Guid.NewGuid().ToString("N")[..6],
        streetAddress = "1 Test Street",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055550100",
        referredBy = "Google",
    };

    private static Dictionary<string, object?> Merge(object details, object extra)
    {
        var map = new Dictionary<string, object?>();
        foreach (var o in new[] { details, extra })
            foreach (var p in o.GetType().GetProperties())
                map[p.Name] = p.GetValue(o);
        return map;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    // ---------- 1. classes ----------

    [TestMethod]
    public async Task ClassesAreListedWithOffsetTimesAndNoStaffContactDetails()
    {
        var client = NewShopper(out _);
        var response = await client.GetAsync("api/studio/classes");
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);

        var body = JsonDocument.Parse(text).RootElement;
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next week");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(OffsetSuffix.IsMatch(start), start);
            Assert.IsTrue(OffsetSuffix.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
        StringAssert.DoesNotMatch(text, new Regex("email|phone|address", RegexOptions.IgnoreCase));
    }

    [TestMethod]
    public async Task DefaultRangeIsTodayAndTheNextSevenDays()
    {
        var client = NewShopper(out _);
        var text = await client.GetStringAsync("api/studio/classes");
        var latest = JsonDocument.Parse(text).RootElement.GetProperty("classes").EnumerateArray()
            .Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!)).Max();
        Assert.IsTrue(latest < DateTimeOffset.UtcNow.AddDays(9), "no class beyond the default eight days");
    }

    [TestMethod]
    public async Task ClassRangeCanBeGivenAndIsValidated()
    {
        var client = NewShopper(out _);
        var from = DateTime.UtcNow.Date.AddDays(1);
        var ok = await client.GetAsync($"api/studio/classes?from={from:yyyy-MM-dd}&to={from.AddDays(2):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);

        var backwards = await client.GetAsync($"api/studio/classes?from={from:yyyy-MM-dd}&to={from.AddDays(-2):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.BadRequest, backwards.StatusCode);

        var tooLong = await client.GetAsync($"api/studio/classes?from={from:yyyy-MM-dd}&to={from.AddDays(90):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [TestMethod]
    public async Task EveryDayOfTheRangeIsCoveredIncludingTheLastAndNothingOutsideIt()
    {
        var client = NewShopper(out _);
        var first = DateTime.UtcNow.Date.AddDays(2);
        var last = first.AddDays(2);
        var text = await client.GetStringAsync($"api/studio/classes?from={first:yyyy-MM-dd}&to={last:yyyy-MM-dd}");
        var days = JsonDocument.Parse(text).RootElement.GetProperty("classes").EnumerateArray()
            .Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!).Date).ToList();

        Assert.IsTrue(days.All(d => d >= first && d <= last), "nothing outside the range");
        Assert.IsTrue(days.Contains(first) && days.Contains(last), "the first and the last day are both listed");

        var single = await client.GetStringAsync($"api/studio/classes?from={last:yyyy-MM-dd}&to={last:yyyy-MM-dd}");
        var onlyLast = JsonDocument.Parse(single).RootElement.GetProperty("classes").EnumerateArray()
            .Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!).Date).ToList();
        Assert.IsTrue(onlyLast.Count > 0 && onlyLast.All(d => d == last));
    }

    [TestMethod]
    public async Task ClassesNeedASignedInCaller()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---------- 2. session times ----------

    [TestMethod]
    public async Task SessionTimesCoverEveryDayOfTheRangeWithOffsets()
    {
        var client = NewShopper(out _);
        var from = DateTime.UtcNow.Date.AddDays(3);
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId={SandboxSessionTypeId}&from={from:yyyy-MM-dd}&to={from.AddDays(1):yyyy-MM-dd}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);

        var slots = JsonDocument.Parse(text).RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).Date).Distinct().Count();
        Assert.AreEqual(2, days);
        foreach (var s in slots.Take(20))
        {
            Assert.IsTrue(OffsetSuffix.IsMatch(s.GetProperty("startTime").GetString()!));
            var start = DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(60), end - start);
        }
    }

    [TestMethod]
    public async Task SessionTimesRefuseAnUnknownSessionTypeAndMissingArguments()
    {
        var client = NewShopper(out _);
        var from = DateTime.UtcNow.Date.AddDays(1);
        var unknown = await client.GetAsync($"api/studio/slots?sessionTypeId=987654&from={from:yyyy-MM-dd}&to={from:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        var missing = await client.GetAsync("api/studio/slots");
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    // ---------- 3 + 4. book and cancel a class ----------

    private static async Task<int> AnyClassIdAsync(HttpClient client)
    {
        var from = DateTime.UtcNow.Date.AddDays(1);
        var text = await client.GetStringAsync($"api/studio/classes?from={from:yyyy-MM-dd}&to={from.AddDays(6):yyyy-MM-dd}");
        var classes = JsonDocument.Parse(text).RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        return classes[0].GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var shopper = NewShopper(out _);
        var classId = await AnyClassIdAsync(shopper);
        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "homeLocationId");
    }

    [TestMethod]
    public async Task ABookingIsMadeOnceEvenWhenTheRequestIsRepeatedAndCanBeCancelled()
    {
        var shopper = NewShopper(out _);
        var classId = await AnyClassIdAsync(shopper);
        var request = Merge(FirstBookingDetails(), new { classId });

        // the app sends it again when it gets no answer: two requests at once, then a third
        var both = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/studio/class-bookings", request),
            shopper.PostAsJsonAsync("api/studio/class-bookings", request));
        var texts = await Task.WhenAll(both.Select(r => r.Content.ReadAsStringAsync()));
        foreach (var (r, t) in both.Zip(texts)) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, t);

        var third = await shopper.PostAsJsonAsync("api/studio/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.OK, third.StatusCode);

        var ids = texts.Select(t => JsonDocument.Parse(t).RootElement.GetProperty("booking").GetProperty("bookingId").GetInt64())
            .Append((await Json(third)).GetProperty("booking").GetProperty("bookingId").GetInt64()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count, "one booking for every copy of the request");

        var booking = (await Json(third)).GetProperty("booking");
        Assert.IsTrue(OffsetSuffix.IsMatch(booking.GetProperty("startTime").GetString()!));

        // someone else cannot cancel it
        var other = NewShopper(out _);
        var stranger = await other.DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);

        // the owner can, and asking again still answers success
        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var again = await shopper.DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);

        // and the place can be booked again afterwards
        var rebook = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, rebook.StatusCode, await rebook.Content.ReadAsStringAsync());
        var rebooked = (await Json(rebook)).GetProperty("booking").GetProperty("bookingId").GetInt64();
        await shopper.DeleteAsync($"api/studio/class-bookings/{rebooked}");
    }

    [TestMethod]
    public async Task AClassThatIsNotInTheTimetableIsRefusedWithAReason()
    {
        var shopper = NewShopper(out _);
        var request = Merge(FirstBookingDetails(), new { classId = 1 });
        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(response)).GetProperty("Message").GetString()));
    }

    // ---------- 3 + 4. book and cancel a one-to-one session ----------

    [TestMethod]
    public async Task AppointmentsAreBookedOnceAndCancelledByTheirOwner()
    {
        var shopper = NewShopper(out _);
        var from = DateTime.UtcNow.Date.AddDays(1);
        var slotsText = await shopper.GetStringAsync($"api/studio/slots?sessionTypeId={SandboxSessionTypeId}&from={from:yyyy-MM-dd}&to={from.AddDays(2):yyyy-MM-dd}");
        var slots = JsonDocument.Parse(slotsText).RootElement.GetProperty("slots").EnumerateArray()
            .Select(s => s.GetProperty("startTime").GetString()!).ToList();

        long? booked = null;
        var lastRefusal = string.Empty;
        var details = FirstBookingDetails();
        // a session time says nothing about trainers: try times until one has a trainer free
        foreach (var start in slots.Where((_, i) => i % 12 == 0).Take(40))
        {
            var request = Merge(details, new { sessionTypeId = SandboxSessionTypeId, startTime = start });
            var response = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", request);
            var text = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.OK)
            {
                booked = JsonDocument.Parse(text).RootElement.GetProperty("booking").GetProperty("bookingId").GetInt64();
                var repeat = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", request);
                Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
                Assert.AreEqual(booked, (await Json(repeat)).GetProperty("booking").GetProperty("bookingId").GetInt64());
                break;
            }
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, text);
            lastRefusal = text;
        }
        if (booked is null) Assert.Inconclusive("the sandbox has no free trainer for that session type in the coming days: " + lastRefusal);

        var stranger = await NewShopper(out _).DeleteAsync($"api/studio/appointment-bookings/{booked}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/appointment-bookings/{booked}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var again = await shopper.DeleteAsync($"api/studio/appointment-bookings/{booked}");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
    }

    // ---------- 5. trainers ----------

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await NewShopper(out _).GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("api/studio/admin/trainers");
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
        var body = JsonDocument.Parse(text).RootElement;
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _) && trainers[0].TryGetProperty("mobilePhone", out _));
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(trainers.Select(t => t.GetProperty("id").GetInt64()).Distinct().Count(), trainers.Count, "no trainer twice across pages");
    }

    // ---------- 6. a front-desk operator books for a shopper ----------

    [TestMethod]
    public async Task AnAdministratorPlacesAShopperInAClass()
    {
        var shopper = NewShopper(out var username);
        var classId = await AnyClassIdAsync(shopper);
        var admin = Admin();

        // the shopper has no studio client yet
        var early = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = username, classId });
        Assert.AreEqual(HttpStatusCode.NotFound, early.StatusCode);

        // a shopper cannot use the staff endpoint
        var denied = await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = username, classId });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        // the shopper becomes a studio client with a first booking of a class, then cancels it
        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", Merge(FirstBookingDetails(), new { classId }));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var firstId = (await Json(first)).GetProperty("booking").GetProperty("bookingId").GetInt64();
        await shopper.DeleteAsync($"api/studio/class-bookings/{firstId}");

        var placed = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = username, classId });
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var placedId = (await Json(placed)).GetProperty("booking").GetProperty("bookingId").GetInt64();
        await shopper.DeleteAsync($"api/studio/class-bookings/{placedId}");
    }
}
