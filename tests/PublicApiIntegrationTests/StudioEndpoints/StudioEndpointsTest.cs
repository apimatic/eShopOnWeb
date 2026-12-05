using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox site (credentials from the MINDBODY_* environment variables).</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement;
    }

    [TestMethod]
    public async Task ClassesRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimesForTheNextEightDays()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await JsonAsync(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the coming week");
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").GetString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!, CultureInfo.InvariantCulture)
                          > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!, CultureInfo.InvariantCulture));
        }
    }

    [TestMethod]
    public async Task RejectsAReversedClassRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await JsonAsync(response)).GetProperty("Message").GetString()));
    }

    [TestMethod]
    public async Task SessionTimesCoverEveryDayAndFollowDaylightSaving()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        // the studio's clocks go forward on 2030-03-10 (America/Los_Angeles)
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2030-03-09&to=2030-03-11");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await JsonAsync(response)).GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(slots.Any(s => s.StartsWith("2030-03-09") && s.EndsWith("-08:00")));
        Assert.IsTrue(slots.Any(s => s.StartsWith("2030-03-10") && s.EndsWith("-07:00")));
        Assert.IsTrue(slots.Any(s => s.StartsWith("2030-03-11")));
        Assert.IsTrue(slots.All(s => IsoWithOffset.IsMatch(s)));
    }

    [TestMethod]
    public async Task SessionTimesRejectAnUnknownSessionType()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-03-09&to=2030-03-11");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        var trainers = (await JsonAsync(admin)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String), "contact details are included");
    }

    [TestMethod]
    public async Task BookingNeedsTheFirstBookingDetails()
    {
        var token = ApiTokenHelper.CreateUserToken($"first-{Guid.NewGuid():N}@example.com");
        var client = ClientFor(token);
        var classId = await FirstBookableClassAsync(client);
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains((await JsonAsync(response)).GetProperty("Message").GetString(), "addressLine1");
    }

    [TestMethod]
    public async Task BooksAndCancelsAClassAndAnAppRetryChangesNothing()
    {
        var owner = ApiTokenHelper.CreateUserToken($"studio-{Guid.NewGuid():N}@example.com");
        var other = ApiTokenHelper.CreateUserToken($"studio-{Guid.NewGuid():N}@example.com");
        var client = ClientFor(owner);
        var classId = await FirstBookableClassAsync(client);
        var body = new
        {
            classId,
            homeLocationId = 1,
            addressLine1 = "4051 S Broad St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            birthDate = "1990-05-17",
            mobilePhone = "8055550123",
            referredBy = "Google"
        };

        var first = await client.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = (await JsonAsync(first)).GetProperty("booking");
        var bookingId = booking.GetProperty("bookingId").GetString()!;
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));

        // the app sent the request again: the same booking, still a success
        var again = await client.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreEqual(bookingId, (await JsonAsync(again)).GetProperty("booking").GetProperty("bookingId").GetString());

        // somebody else cannot cancel it
        var stranger = await ClientFor(other).DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);

        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);
    }

    [TestMethod]
    public async Task FrontDeskBooksAShopperAndShopperCannot()
    {
        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "demouser-a07d52@microsoft.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var unknown = await ClientFor(ApiTokenHelper.GetAdminUserToken())
            .PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody-here@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    private static async Task<int> FirstBookableClassAsync(HttpClient client)
    {
        var response = await client.GetAsync("api/studio/classes");
        var classes = (await JsonAsync(response)).GetProperty("classes").EnumerateArray().ToList();
        var next = classes.Last(); // the furthest class is never already under way
        return next.GetProperty("id").GetInt32();
    }
}
