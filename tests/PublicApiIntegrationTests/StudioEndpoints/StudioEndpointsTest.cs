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
/// End-to-end against the real Mindbody sandbox (credentials come from the environment, see ProgramTest).
/// Nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex WithOffset = new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$");

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper(string name) => ClientFor(ApiTokenHelper.GetUserToken(name));

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string NewUser() => $"shopper{Guid.NewGuid():N}@example.com";

    private static object FirstBooking(int classId, string howHeard = "Google") => new
    {
        classId,
        homeLocationId = 1,
        streetAddress = "123 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055550123",
        howHeard,
    };

    private static async Task<int[]> BookableClasses()
    {
        var to = DateTime.UtcNow.AddDays(14).ToString("yyyy-MM-dd");
        var body = await Json(await Shopper(NewUser()).GetAsync("api/studio/classes?to=" + to));
        return body.GetProperty("classes").EnumerateArray()
            .Where(c => c.GetProperty("spotsLeft").GetInt32() > 3)
            .Select(c => c.GetProperty("id").GetInt32())
            .ToArray();
    }

    [TestMethod]
    public async Task ClassesNeedSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var response = await Shopper(NewUser()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var classes = (await Json(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes this week");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            StringAssert.Matches(start, WithOffset);
            StringAssert.Matches(end, WithOffset);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsFalse(c.TryGetProperty("email", out _), "shoppers never see trainer contact details");
        }
    }

    [TestMethod]
    public async Task ClassRangeIsValidated()
    {
        var response = await Shopper(NewUser()).GetAsync("api/studio/classes?from=2026-12-10&to=2026-12-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsTrue((await Json(response)).GetProperty("message").GetString()!.Length > 0);
    }

    [TestMethod]
    public async Task ListsSessionTimesPerDay()
    {
        var response = await Shopper(NewUser()).GetAsync("api/studio/slots?sessionTypeId=23&from=2027-01-04&to=2027-01-05");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var s in slots)
        {
            StringAssert.Matches(s.GetProperty("startTime").GetString()!, WithOffset);
            StringAssert.Matches(s.GetProperty("endTime").GetString()!, WithOffset);
        }
        // January: the studio (Pacific time) is at -08:00
        Assert.IsTrue(slots.All(s => s.GetProperty("startTime").GetString()!.EndsWith("-08:00")));
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        CollectionAssert.AreEquivalent(new[] { "2027-01-04", "2027-01-05" }, days);
    }

    [TestMethod]
    public async Task SessionTimesAcrossDaylightSavingKeepTheWallClock()
    {
        var response = await Shopper(NewUser()).GetAsync("api/studio/slots?sessionTypeId=23&from=2027-03-13&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var starts = (await Json(response)).GetProperty("slots").EnumerateArray()
            .Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(starts.Any(s => s.StartsWith("2027-03-13T09:00:00-08:00")));
        Assert.IsTrue(starts.Any(s => s.StartsWith("2027-03-15T09:00:00-07:00")));
    }

    [TestMethod]
    public async Task UnknownSessionTypeIsNotFound()
    {
        var response = await Shopper(NewUser()).GetAsync("api/studio/slots?sessionTypeId=999999&from=2027-01-04&to=2027-01-05");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var response = await Shopper(NewUser()).PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains((await Json(response)).GetProperty("message").GetString(), "dateOfBirth");
    }

    [TestMethod]
    public async Task ReferralMustBeOneTheStudioKnows()
    {
        var classId = (await BookableClasses()).First();
        var response = await Shopper(NewUser()).PostAsJsonAsync("api/studio/class-bookings", FirstBooking(classId, "A dream"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownClassIsNotFound()
    {
        var response = await Shopper(NewUser()).PostAsJsonAsync("api/studio/class-bookings", FirstBooking(2147000000));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task BookRepeatAndCancelAClass()
    {
        var classId = (await BookableClasses()).First();
        var shopper = Shopper(NewUser());

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBooking(classId));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var bookingId = booking.GetProperty("bookingId").GetString()!;
        Assert.AreEqual("booked", booking.GetProperty("status").GetString());

        // the app asks again when it got no answer in time: same success, same booking
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetString());

        // somebody else cannot cancel it, and the other kind of route does not find it
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper(NewUser()).DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("cancelled", (await Json(cancel)).GetProperty("status").GetString());

        // cancelling again (a retry) is the same success
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // and the place can be booked again
        var rebook = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, rebook.StatusCode, await rebook.Content.ReadAsStringAsync());
        Assert.AreEqual("booked", (await Json(rebook)).GetProperty("status").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministrators()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper(NewUser()).GetAsync("api/studio/admin/trainers")).StatusCode);

        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode, await admin.Content.ReadAsStringAsync());
        var trainers = (await Json(admin)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.All(t => t.TryGetProperty("email", out _) && t.TryGetProperty("mobilePhone", out _)));
    }

    [TestMethod]
    public async Task AdminBooksAShopperIntoAClass()
    {
        var user = NewUser();
        var classes = await BookableClasses();
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var shopper = Shopper(user);

        // a shopper without a studio client yet cannot be placed by the desk
        Assert.AreEqual(HttpStatusCode.Conflict,
            (await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = user, classId = classes[0] })).StatusCode);
        // and a shopper cannot use the desk's route
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = user, classId = classes[0] })).StatusCode);

        // the shopper becomes a client with a first booking; then the desk places them in another class
        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBooking(classes[1]));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());

        var placed = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = user, classId = classes[0] });
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var placedId = (await Json(placed)).GetProperty("bookingId").GetString();

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{placedId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK,
            (await shopper.DeleteAsync($"api/studio/class-bookings/{(await Json(first)).GetProperty("bookingId").GetString()}")).StatusCode);
    }

    [TestMethod]
    public async Task BookRepeatAndCancelAnAppointment()
    {
        var shopper = Shopper(NewUser());
        var day = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var slots = (await Json(await shopper.GetAsync($"api/studio/slots?sessionTypeId=23&from={day}&to={day}")))
            .GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);

        // a time nobody has a trainer for is refused with a reason (4xx); the first offered time with a free trainer books
        HttpResponseMessage? booked = null;
        string? startTime = null;
        foreach (var slot in slots)
        {
            startTime = slot.GetProperty("startTime").GetString()!;
            booked = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", new
            {
                sessionTypeId = 23,
                startTime,
                homeLocationId = 1,
                streetAddress = "123 Main St",
                city = "San Luis Obispo",
                state = "CA",
                postalCode = "93401",
                dateOfBirth = "1990-05-17",
                mobilePhone = "8055550123",
                howHeard = "Google",
            });
            if (booked.StatusCode == HttpStatusCode.OK) break;
            Assert.IsTrue((int)booked.StatusCode is >= 400 and < 500, await booked.Content.ReadAsStringAsync());
        }
        Assert.AreEqual(HttpStatusCode.OK, booked!.StatusCode, await booked.Content.ReadAsStringAsync());
        var booking = await Json(booked);
        var bookingId = booking.GetProperty("bookingId").GetString()!;
        StringAssert.Matches(booking.GetProperty("startTime").GetString()!, WithOffset);

        var again = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 23, startTime });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetString());

        var cancel = await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }
}
