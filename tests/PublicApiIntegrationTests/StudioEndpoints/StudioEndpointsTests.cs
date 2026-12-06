using System;
using System.Collections.Generic;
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
/// These talk to the real Mindbody sandbox (Mindbody:* settings from user-secrets or environment); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTests
{
    private const string Shopper = "demouser-ed1cd8@microsoft.com";      // seeded eShop identity
    private const string OtherShopper = "admin-ed1cd8@microsoft.com";    // seeded, used as "someone else"

    private static readonly object NewClientDetails = new
    {
        firstName = "Eshop",
        lastName = "Tester",
        streetAddress = "1 Test Street",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-04-12",
        mobilePhone = "8055550100",
        referralSource = "Google",
    };

    private static HttpClient As(string user, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetSeededUserToken(user, roles));
        return client;
    }

    private static HttpClient Admin() => As(OtherShopper, "Administrators");

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string Body(object o) => JsonSerializer.Serialize(o);

    private static StringContent Content(object o) => new(Body(o), System.Text.Encoding.UTF8, "application/json");

    private static void AssertIsoWithOffset(string value)
    {
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(value, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$"), $"not ISO-8601 with an offset: {value}");
    }

    private static async Task<JsonElement> UpcomingClass(HttpClient client, int skip = 0)
    {
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var classes = (await Json(response)).GetProperty("classes").EnumerateArray()
            .Where(c => DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.UtcNow.AddHours(2))
            .Where(c => c.GetProperty("booked").GetInt32() < c.GetProperty("capacity").GetInt32())
            .ToList();
        Assert.IsTrue(classes.Count > skip, "the sandbox has no upcoming class with room");
        return classes[skip];
    }

    [TestMethod]
    public async Task EveryStudioEndpointNeedsASignedInCaller()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/studio/class-bookings", Content(new { classId = 1 }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task TheBaseUrlSettingIsUsedVerbatimInsteadOfThePublicAddress()
    {
        // Nothing listens there: if the override is honoured the studio cannot be reached, and the answer says so.
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.UseSetting("Mindbody:BaseUrl", "http://127.0.0.1:9"));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetSeededUserToken(Shopper));
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(response)).GetProperty("Message").GetString()));
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7Days()
    {
        var response = await As(Shopper).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        Assert.IsFalse(body.GetProperty("isTruncated").GetBoolean());
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            AssertIsoWithOffset(c.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
        }
        var days = classes.Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!).Date).Distinct().ToList();
        Assert.IsTrue(days.Max() - days.Min() <= TimeSpan.FromDays(7));
        Assert.AreEqual(classes.Count, classes.Select(c => c.GetProperty("id").GetInt32()).Distinct().Count(), "a class is listed twice");
    }

    [TestMethod]
    public async Task ClassesCanBeListedForARangeAndRejectABackwardsRange()
    {
        var client = As(Shopper);
        var response = await client.GetAsync("api/studio/classes?from=2026-12-14&to=2026-12-16");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        foreach (var c in (await Json(response)).GetProperty("classes").EnumerateArray())
        {
            var day = c.GetProperty("startTime").GetString()!.Substring(0, 10);
            Assert.IsTrue(string.CompareOrdinal(day, "2026-12-14") >= 0 && string.CompareOrdinal(day, "2026-12-16") <= 0, day);
        }
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2026-12-16&to=2026-12-14")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=nonsense")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOnEveryDayWithAnEndTime()
    {
        var client = As(Shopper);
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-01&to=2027-03-03");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0 && slots.Count % 3 == 0, $"{slots.Count} slots");
        foreach (var s in slots)
        {
            AssertIsoWithOffset(s.GetProperty("startTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(60), DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!));
        }
        Assert.AreEqual(3, slots.Select(s => s.GetProperty("startTime").GetString()!.Substring(0, 10)).Distinct().Count());
        // The studio is in America/Los_Angeles: March 1st is on standard time (-08:00), and so is the 3rd.
        Assert.IsTrue(slots.All(s => s.GetProperty("startTime").GetString()!.EndsWith("-08:00")));
    }

    [TestMethod]
    public async Task SlotsRejectBadInput()
    {
        var client = As(Shopper);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?from=2027-03-01&to=2027-03-03")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-05&to=2027-03-03")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2027-03-01&to=2027-03-03")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForTheFrontDeskOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await As(Shopper).GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        Assert.IsFalse(body.GetProperty("isTruncated").GetBoolean());
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 100, $"{trainers.Count} trainers: more than one page must be walked");
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String || t.GetProperty("address").ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var klass = await UpcomingClass(As(Shopper));
        var response = await As(Shopper).PostAsync("api/studio/class-bookings", Content(new { classId = klass.GetProperty("id").GetInt32() }));
        // Either the shopper is already a studio client (an earlier run) or the details are asked for.
        if (response.StatusCode != HttpStatusCode.OK)
        {
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            StringAssert.Contains((await Json(response)).GetProperty("Message").GetString(), "firstName");
        }
    }

    [TestMethod]
    public async Task ABookingIsRepeatableAndCancellableByItsOwnerOnly()
    {
        var shopper = As(Shopper);
        var klass = await UpcomingClass(shopper, 1);
        var classId = klass.GetProperty("id").GetInt32();
        var details = JsonSerializer.SerializeToElement(NewClientDetails);
        var request = new Dictionary<string, object?> { ["classId"] = classId, ["homeLocationId"] = klass.GetProperty("locationId").GetInt32() };
        foreach (var p in details.EnumerateObject()) request[p.Name] = p.Value;

        var first = await shopper.PostAsync("api/studio/class-bookings", Content(request));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(bookingId > 0);
        AssertIsoWithOffset(booking.GetProperty("startTime").GetString()!);

        // The app asks again because it got no answer in time: same booking, still a success.
        var again = await shopper.PostAsync("api/studio/class-bookings", Content(request));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // Two at once never double-book.
        var both = await Task.WhenAll(shopper.PostAsync("api/studio/class-bookings", Content(request)), shopper.PostAsync("api/studio/class-bookings", Content(request)));
        Assert.IsTrue(both.All(r => r.StatusCode == HttpStatusCode.OK));

        // Someone else's booking is not theirs to cancel.
        Assert.AreEqual(HttpStatusCode.NotFound, (await As(OtherShopper).DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/class-bookings/123456789")).StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // And the place can be booked again afterwards.
        var rebook = await shopper.PostAsync("api/studio/class-bookings", Content(request));
        Assert.AreEqual(HttpStatusCode.OK, rebook.StatusCode, await rebook.Content.ReadAsStringAsync());
        var newId = (await Json(rebook)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{newId}")).StatusCode);
    }

    [TestMethod]
    public async Task ABookingOfAnUnknownClassIsRefusedWithAReason()
    {
        var response = await As(Shopper).PostAsync("api/studio/class-bookings", Content(new { classId = 987654321 }));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(response)).GetProperty("Message").GetString()));
    }

    [TestMethod]
    public async Task TheFrontDeskCanPlaceAShopperInAClass()
    {
        var klass = await UpcomingClass(Admin(), 2);
        var classId = klass.GetProperty("id").GetInt32();
        var admin = Admin();

        // The shopper has to be a studio client first (they are, once any booking test has run).
        var shopper = As(Shopper);
        var details = JsonSerializer.SerializeToElement(NewClientDetails);
        var warmUp = new Dictionary<string, object?> { ["classId"] = classId, ["homeLocationId"] = klass.GetProperty("locationId").GetInt32() };
        foreach (var p in details.EnumerateObject()) warmUp[p.Name] = p.Value;
        var own = await shopper.PostAsync("api/studio/class-bookings", Content(warmUp));
        Assert.AreEqual(HttpStatusCode.OK, own.StatusCode, await own.Content.ReadAsStringAsync());
        var ownId = (await Json(own)).GetProperty("bookingId").GetInt64();

        // Already booked by the shopper: the front desk's request is a repeat and succeeds with the same booking.
        var placed = await admin.PostAsync("api/studio/admin/class-bookings", Content(new { userName = Shopper, classId }));
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        Assert.AreEqual(ownId, (await Json(placed)).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/studio/admin/class-bookings", Content(new { userName = Shopper, classId }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await admin.PostAsync("api/studio/admin/class-bookings", Content(new { userName = "nobody@example.com", classId }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PostAsync("api/studio/admin/class-bookings", Content(new { classId }))).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{ownId}")).StatusCode);
    }

    [TestMethod]
    public async Task AOneToOneSessionCanBeBookedAndCancelled()
    {
        var shopper = As(Shopper);
        var details = JsonSerializer.SerializeToElement(NewClientDetails);
        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd");
        var slots = await Json(await shopper.GetAsync($"api/studio/slots?sessionTypeId=200&from={from}&to={to}"));

        long? bookingId = null;
        var refusals = new List<string>();
        JsonElement booked = default;
        string? startTime = null;
        foreach (var slot in slots.GetProperty("slots").EnumerateArray().Where((_, i) => i % 3 == 0).Take(40))
        {
            startTime = slot.GetProperty("startTime").GetString()!;
            var request = new Dictionary<string, object?> { ["sessionTypeId"] = 200, ["locationId"] = 1, ["startTime"] = startTime };
            foreach (var p in details.EnumerateObject()) request[p.Name] = p.Value;
            request["homeLocationId"] = 1;
            var response = await shopper.PostAsync("api/studio/appointment-bookings", Content(request));
            if (response.StatusCode == HttpStatusCode.OK)
            {
                booked = await Json(response);
                bookingId = booked.GetProperty("bookingId").GetInt64();
                var again = await shopper.PostAsync("api/studio/appointment-bookings", Content(request));
                Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
                Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());
                break;
            }
            Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            refusals.Add($"{startTime} {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
        Assert.IsNotNull(bookingId, "no slot in the sandbox could be booked: " + string.Join(" | ", refusals.Take(6)));
        Assert.AreEqual(DateTimeOffset.Parse(startTime!), DateTimeOffset.Parse(booked.GetProperty("startTime").GetString()!));

        Assert.AreEqual(HttpStatusCode.NotFound, (await As(OtherShopper).DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }
}
