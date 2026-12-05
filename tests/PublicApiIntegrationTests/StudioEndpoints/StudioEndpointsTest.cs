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
/// These run against the real Mindbody sandbox (credentials come from the `Mindbody:` user-secrets);
/// Mindbody is not stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // an ISO-8601 date-time that ends in a UTC offset
    private static readonly Regex OffsetDateTime = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper(string name) => ClientFor(ApiTokenHelper.GetUserToken(name));
    private static HttpClient Admin() => ClientFor(ApiTokenHelper.GetAdminUserToken());

    private static string NewShopperName() => $"studio.test.{Guid.NewGuid():N}@example.com";

    private static object FirstBookingDetails(string referredBy = "Google") => new
    {
        homeLocationId = 1,
        addressLine1 = "1 Main Street",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        birthDate = "1990-05-01",
        mobilePhone = "8055550100",
        referredBy,
    };

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task RoutesRequireAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots?sessionTypeId=264&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync($"api/studio/class-bookings/{Guid.NewGuid()}")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenToShoppers()
    {
        var client = Shopper(NewShopperName());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await client.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsAttendableClassesWithOffsetTimes()
    {
        var response = await Shopper(NewShopperName()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        var body = await Json(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next week");
        foreach (var c in classes)
        {
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, OffsetDateTime);
            StringAssert.Matches(c.GetProperty("endTime").GetString()!, OffsetDateTime);
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!) > DateTimeOffset.UtcNow);
        }
    }

    [TestMethod]
    public async Task RejectsAnInvertedClassRange()
    {
        var response = await Shopper(NewShopperName()).GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsSessionTimesForEachDayWithOffsets()
    {
        var response = await Shopper(NewShopperName()).GetAsync("api/studio/slots?sessionTypeId=264&from=2030-03-04&to=2030-03-05");
        response.EnsureSuccessStatusCode();
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var s in slots)
        {
            StringAssert.Matches(s.GetProperty("startTime").GetString()!, OffsetDateTime);
            Assert.IsTrue(DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!));
        }
        var days = slots.Select(s => s.GetProperty("startTime").GetString()!.Substring(0, 10)).Distinct().ToList();
        CollectionAssert.AreEquivalent(new[] { "2030-03-04", "2030-03-05" }, days);
    }

    [TestMethod]
    public async Task SessionTimesRejectUnknownTypeAndBadRange()
    {
        var client = Shopper(NewShopperName());
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-03-04&to=2030-03-05")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=264&from=2030-03-05&to=2030-03-04")).StatusCode);
    }

    [TestMethod]
    public async Task AdminSeesTrainersWithContactDetails()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        var body = await Json(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String
                                       || t.GetProperty("homePhone").ValueKind == JsonValueKind.String));
        Assert.AreEqual(JsonValueKind.False, body.GetProperty("isPartial").ValueKind);
    }

    private static async Task<int> FirstBookableClassId()
    {
        var response = await Shopper(NewShopperName()).GetAsync($"api/studio/classes?from={DateTime.UtcNow.AddDays(1):yyyy-MM-dd}&to={DateTime.UtcNow.AddDays(6):yyyy-MM-dd}");
        response.EnsureSuccessStatusCode();
        var classes = (await Json(response)).GetProperty("classes").EnumerateArray()
            .Where(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2).ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox has a bookable class in the coming week");
        return classes[0].GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task FirstBookingNeedsDetailsAndAReferralTheStudioKnows()
    {
        var classId = await FirstBookableClassId();
        var client = Shopper(NewShopperName());

        var missing = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, missing.StatusCode);

        var badReferral = await client.PostAsJsonAsync("api/studio/class-bookings",
            new { classId, client = FirstBookingDetails("no such referral type") });
        Assert.AreEqual(HttpStatusCode.BadRequest, badReferral.StatusCode);
    }

    [TestMethod]
    public async Task BookingARepeatedClassRequestGivesTheSameBookingAndOnlyTheOwnerCanCancel()
    {
        var classId = await FirstBookableClassId();
        var name = NewShopperName();
        var client = Shopper(name);

        var first = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId, client = FirstBookingDetails() });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var bookingId = (await Json(first)).GetProperty("bookingId").GetGuid();

        // the app sends it again when it got no answer: still a success, same booking
        var again = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.IsTrue(again.IsSuccessStatusCode);
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetGuid());

        // someone else cannot cancel it
        var other = await Shopper(NewShopperName()).DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
        // and it is not an appointment booking
        var wrongKind = await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, wrongKind.StatusCode);

        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NoContent, cancel.StatusCode);
        var cancelAgain = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NoContent, cancelAgain.StatusCode);
    }

    [TestMethod]
    public async Task FrontDeskBooksAKnownShopperAndRefusesAnUnknownOne()
    {
        var classId = await FirstBookableClassId();
        var name = NewShopperName();
        var shopper = Shopper(name);
        var booked = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId, client = FirstBookingDetails() });
        Assert.AreEqual(HttpStatusCode.Created, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        await shopper.DeleteAsync($"api/studio/class-bookings/{(await Json(booked)).GetProperty("bookingId").GetGuid()}");

        var unknown = await Admin().PostAsJsonAsync("api/studio/admin/class-bookings",
            new { shopper = NewShopperName(), classId });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);

        var placed = await Admin().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId });
        Assert.AreEqual(HttpStatusCode.Created, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        await shopper.DeleteAsync($"api/studio/class-bookings/{(await Json(placed)).GetProperty("bookingId").GetGuid()}");
    }
}
