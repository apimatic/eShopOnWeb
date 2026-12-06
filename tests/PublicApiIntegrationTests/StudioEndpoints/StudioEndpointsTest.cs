using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>These tests call the real Mindbody sandbox through the app; nothing is stubbed.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static readonly object FirstBookingDetails = new
    {
        firstName = "Studio",
        lastName = "Tester",
        homeLocationId = 1,
        addressLine1 = "1 Test Street",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-04-12",
        mobilePhone = "8055550123",
        howHeard = "Google",
    };

    private static Dictionary<string, object?> With(object details, params (string Key, object? Value)[] extra)
    {
        var d = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(details))!;
        foreach (var (k, v) in extra) d[k] = v;
        return d;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesListWithOffsetsForTheDefaultRange()
    {
        var (_, token) = await ProgramTest.NewShopperAsync();
        var response = await As(token).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var json = await Json(response);
        var classes = json.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable should have classes in the next week");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            StringAssert.Matches(start, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)$"));
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow.AddMinutes(-1), "only classes that have not started");
        }
        var starts = classes.Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!)).ToList();
        Assert.IsTrue(starts.SequenceEqual(starts.OrderBy(x => x)));
    }

    [TestMethod]
    public async Task ClassesRejectBackwardsRange()
    {
        var (_, token) = await ProgramTest.NewShopperAsync();
        var response = await As(token).GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEachDayWithStartAndEnd()
    {
        var (_, token) = await ProgramTest.NewShopperAsync();
        var from = DateTime.UtcNow.Date.AddDays(10);
        var response = await As(token).GetAsync($"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={from.AddDays(1):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 2);
        foreach (var s in slots)
        {
            var start = DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(60), end - start);
        }
        Assert.AreEqual(0, slots.Count % 2, "two days with the same grid of start times");
    }

    [TestMethod]
    public async Task SlotsRejectUnknownSessionTypeAndMissingDates()
    {
        var (_, token) = await ProgramTest.NewShopperAsync();
        var client = As(token);
        var unknown = await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        var missing = await client.GetAsync("api/studio/slots?sessionTypeId=200");
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var (_, shopper) = await ProgramTest.NewShopperAsync();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await As(shopper).GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await As(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var trainers = (await Json(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String), "contact details are included");
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var (_, token) = await ProgramTest.NewShopperAsync();
        var client = As(token);
        var classes = await Json(await client.GetAsync("api/studio/classes"));
        var classId = classes.GetProperty("classes")[0].GetProperty("id").GetInt32();
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "firstName");
    }

    [TestMethod]
    public async Task BookAClassRepeatedRequestsSucceedAndCancelIsOwnedByTheShopper()
    {
        var (_, token) = await ProgramTest.NewShopperAsync();
        var client = As(token);
        var classes = (await Json(await client.GetAsync("api/studio/classes"))).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);

        HttpResponseMessage? booked = null;
        int classId = 0;
        string? lastError = null;
        foreach (var c in classes.Take(8))
        {
            classId = c.GetProperty("id").GetInt32();
            booked = await client.PostAsJsonAsync("api/studio/class-bookings", With(FirstBookingDetails, ("classId", classId)));
            if (booked.StatusCode == HttpStatusCode.OK) break;
            lastError = await booked.Content.ReadAsStringAsync();
        }
        Assert.AreEqual(HttpStatusCode.OK, booked!.StatusCode, lastError);
        var first = await Json(booked);
        var bookingId = first.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(bookingId > 0);

        // the app resends when it hears nothing: the same success again, same booking
        var again = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // someone else cannot cancel it
        var (_, other) = await ProgramTest.NewShopperAsync();
        var foreign = await As(other).DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, foreign.StatusCode);

        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task OperatorBooksAShopperIntoAClassOnlyOnceTheShopperIsAStudioClient()
    {
        var (name, token) = await ProgramTest.NewShopperAsync();
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var classes = (await Json(await As(token).GetAsync("api/studio/classes"))).GetProperty("classes").EnumerateArray().ToList();

        var notYet = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId = classes[0].GetProperty("id").GetInt32() });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, notYet.StatusCode);

        // register the shopper through a first booking of their own
        var shopper = As(token);
        string? err = "no class booked";
        foreach (var c in classes.Take(8))
        {
            var r = await shopper.PostAsJsonAsync("api/studio/class-bookings", With(FirstBookingDetails, ("classId", c.GetProperty("id").GetInt32())));
            if (r.StatusCode == HttpStatusCode.OK) { err = null; break; }
            err = await r.Content.ReadAsStringAsync();
        }
        Assert.IsNull(err, err);

        // a different class, chosen by the operator
        var booked = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId = classes.Last().GetProperty("id").GetInt32() });
        var body = await booked.Content.ReadAsStringAsync();
        Assert.IsTrue(booked.StatusCode == HttpStatusCode.OK || booked.StatusCode == HttpStatusCode.UnprocessableEntity, body);

        var unknownClass = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId = 987654321 });
        Assert.AreEqual(HttpStatusCode.NotFound, unknownClass.StatusCode);
        var notAdmin = await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, notAdmin.StatusCode);
    }

    [TestMethod]
    public async Task BookAndCancelAOneToOneSession()
    {
        var (_, token) = await ProgramTest.NewShopperAsync();
        var client = As(token);
        var from = DateTime.UtcNow.Date.AddDays(2);
        var slots = (await Json(await client.GetAsync($"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={from.AddDays(4):yyyy-MM-dd}")))
            .GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(slots.Count > 0);

        HttpResponseMessage? ok = null;
        var tried = 0;
        string? lastError = null;
        foreach (var s in slots.Where((_, i) => i % 3 == 0).Take(25))
        {
            tried++;
            var r = await client.PostAsJsonAsync("api/studio/appointment-bookings", With(FirstBookingDetails, ("sessionTypeId", 200), ("startTime", s)));
            if (r.StatusCode == HttpStatusCode.OK) { ok = r; break; }
            lastError = $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}";
            if (r.StatusCode != HttpStatusCode.UnprocessableEntity) break;
        }
        Assert.IsNotNull(ok, $"tried {tried} slots; last: {lastError}");
        var bookingId = (await Json(ok)).GetProperty("bookingId").GetInt64();
        Assert.IsTrue(bookingId > 0);

        var cancel = await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }
}
