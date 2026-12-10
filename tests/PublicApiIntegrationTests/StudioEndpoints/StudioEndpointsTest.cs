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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the real Mindbody sandbox (credentials come from user-secrets or the environment,
/// never from the repository). Each run creates a fresh shopper, so the first-booking path is exercised
/// for real.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private record ClassItem(int Id, DateTimeOffset StartTime, DateTimeOffset EndTime, int? SpotsLeft);
    private record ClassList(ClassItem[] Classes, bool IsComplete);
    private record Booking(Guid BookingId, DateTimeOffset StartTime, DateTimeOffset EndTime);
    private record Failure(string Code, string Reason);

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<string> NewShopperAsync()
    {
        var name = $"studio-test-{Guid.NewGuid():N}@example.com";
        using var scope = ProgramTest.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var result = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, "Pass@word1");
        Assert.IsTrue(result.Succeeded, string.Join(",", result.Errors.Select(e => e.Description)));
        return name;
    }

    private static Dictionary<string, object?> WithDetails(Dictionary<string, object?> body)
    {
        body["homeLocationId"] = 1;
        body["firstName"] = "Test";
        body["lastName"] = "Shopper";
        body["addressLine1"] = "1 Main St";
        body["city"] = "San Luis Obispo";
        body["state"] = "CA";
        body["postalCode"] = "93401";
        body["dateOfBirth"] = "1990-05-17";
        body["mobilePhone"] = "8055550100";
        body["referralSource"] = "Google";
        return body;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultRangeHasTimesWithOffsets()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync();
        var list = JsonSerializer.Deserialize<ClassList>(raw, Json)!;
        Assert.IsTrue(list.IsComplete);
        Assert.IsTrue(list.Classes.Length > 0, "the sandbox timetable should have classes");
        using var doc = JsonDocument.Parse(raw);
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new Regex(@"T\d\d:\d\d:\d\d([+-]\d\d:\d\d|Z)$"));
            StringAssert.Matches(c.GetProperty("endTime").GetString()!, new Regex(@"T\d\d:\d\d:\d\d([+-]\d\d:\d\d|Z)$"));
        }
        Assert.IsTrue(list.Classes.All(c => c.EndTime > c.StartTime));
    }

    [TestMethod]
    public async Task ClassesRejectBackwardsRangeWith400AndReason()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var failure = (await response.Content.ReadFromJsonAsync<Failure>(Json))!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.Reason));
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);
        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        admin.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
        Assert.IsTrue(doc.RootElement.GetProperty("isComplete").GetBoolean());
    }

    [TestMethod]
    public async Task SlotsRejectUnknownSessionTypeAndOverlongRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var unknown = await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        var tooLong = await client.GetAsync("api/studio/slots?sessionTypeId=272&from=2030-01-01&to=2030-06-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListTimesForEachDayWithEndTimes()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var from = DateTime.UtcNow.AddDays(3);
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId=272&from={from:yyyy-MM-dd}&to={from.AddDays(1):yyyy-MM-dd}");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var s in slots)
            Assert.IsTrue(s.GetProperty("endTime").GetDateTimeOffset() > s.GetProperty("startTime").GetDateTimeOffset());
        Assert.AreEqual(2, slots.Select(s => s.GetProperty("startTime").GetDateTimeOffset().Date).Distinct().Count());
    }

    [TestMethod]
    public async Task FirstBookingCreatesClientBooksClassRetryIsIdempotentAndCancelWorks()
    {
        var user = await NewShopperAsync();
        var shopper = ClientFor(ApiTokenHelper.GetTokenFor(user));

        var listResponse = await shopper.GetAsync(
            $"api/studio/classes?from={DateTime.UtcNow.AddDays(2):yyyy-MM-dd}&to={DateTime.UtcNow.AddDays(5):yyyy-MM-dd}");
        var classes = (await listResponse.Content.ReadFromJsonAsync<ClassList>(Json))!.Classes
            .Where(c => c.SpotsLeft is null or > 2).ToList();
        Assert.IsTrue(classes.Count > 0);
        var cls = classes[0];

        // no details -> 400 saying what is missing; nothing is created at the studio
        var bare = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = cls.Id });
        Assert.AreEqual(HttpStatusCode.BadRequest, bare.StatusCode);

        // the app retrying while the first request is still running: one booking, never an error
        var body = WithDetails(new Dictionary<string, object?> { ["classId"] = cls.Id });
        var both = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/studio/class-bookings", body),
            shopper.PostAsJsonAsync("api/studio/class-bookings", body));
        Assert.IsTrue(both.Any(r => r.IsSuccessStatusCode), "one of the concurrent requests must succeed");
        foreach (var r in both)
            Assert.IsTrue(r.IsSuccessStatusCode || r.StatusCode == HttpStatusCode.Conflict, r.StatusCode.ToString());

        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = cls.Id });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        var booking = (await again.Content.ReadFromJsonAsync<Booking>(Json))!;
        Assert.AreEqual(cls.StartTime, booking.StartTime);
        Assert.AreEqual(cls.EndTime, booking.EndTime);
        var repeated = (await (await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = cls.Id }))
            .Content.ReadFromJsonAsync<Booking>(Json))!;
        Assert.AreEqual(booking.BookingId, repeated.BookingId);

        // someone else cannot cancel it
        var stranger = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}")).StatusCode);

        (await shopper.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}")).EnsureSuccessStatusCode();
        // the app retrying the cancel is still a success
        (await shopper.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}")).EnsureSuccessStatusCode();

        // front desk places the same shopper in a class
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var other = classes.Count > 1 ? classes[1] : cls;
        var placed = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = user, classId = other.Id });
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var placedBooking = (await placed.Content.ReadFromJsonAsync<Booking>(Json))!;
        (await shopper.DeleteAsync($"api/studio/class-bookings/{placedBooking.BookingId}")).EnsureSuccessStatusCode();
    }

    [TestMethod]
    public async Task AdminBookingNeedsAnExistingStudioProfileAndAdminRole()
    {
        var user = await NewShopperAsync();
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var noProfile = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = user, classId = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, noProfile.StatusCode);
        var notAdmin = await ClientFor(ApiTokenHelper.GetTokenFor(user))
            .PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = user, classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, notAdmin.StatusCode);
    }

    [TestMethod]
    public async Task AppointmentBookingRetryAndCancel()
    {
        var user = await NewShopperAsync();
        var shopper = ClientFor(ApiTokenHelper.GetTokenFor(user));

        // find an appointment session type with a trainer free soon (the sandbox's data decides which)
        var sdk = ProgramTest.Services.GetRequiredService<MindbodyPublicApiClient>();
        var tokens = ProgramTest.Services.GetRequiredService<StaffTokenProvider>();
        var settings = ProgramTest.Services.GetRequiredService<IOptions<MindbodySettings>>().Value;
        var token = await tokens.GetTokenAsync(default);
        var types = await sdk.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
        { SiteId = settings.SiteId!, Authorization = token, RequestOnlineOnly = true, RequestLimit = 200 });

        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        DateTimeOffset? start = null;
        var typeId = 0;
        foreach (var t in types.SessionTypes!.Where(t => t.Type != null && t.Type.Is("Appointment") && t.Id.HasValue))
        {
            var day = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(3), DateTimeKind.Unspecified);
            var items = await sdk.AppointmentApi.GetBookableItems(new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = settings.SiteId!,
                Authorization = token,
                RequestSessionTypeIds = [t.Id!.Value],
                RequestStartDate = new DateTimeOffset(day, zone.GetUtcOffset(day)),
                RequestEndDate = new DateTimeOffset(day.AddHours(23).AddMinutes(59), zone.GetUtcOffset(day)),
            });
            var a = items.Availabilities?.FirstOrDefault(x => x.StartDateTime.HasValue && x.Staff?.Id != null && x.Location?.Id != null
                && x.StartDateTime.Value.DateTime.Date == day);
            if (a is null) continue;
            typeId = t.Id!.Value;
            var wall = DateTime.SpecifyKind(a.StartDateTime!.Value.DateTime, DateTimeKind.Unspecified);
            start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
            break;
        }
        if (start is null) Assert.Inconclusive("The sandbox has no bookable appointment time to test with.");

        var body = WithDetails(new Dictionary<string, object?> { ["sessionTypeId"] = typeId, ["startTime"] = start });
        var booked = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", body);
        if (booked.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // the studio itself refuses (the sandbox's appointment types can be inactive): the answer is a
            // 4xx with the studio's reason, and the refusal must release the claim so a retry is refused the
            // same way instead of being stuck "in progress"
            var refusal = (await booked.Content.ReadFromJsonAsync<Failure>(Json))!;
            Assert.IsFalse(string.IsNullOrWhiteSpace(refusal.Reason));
            var retried = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", body);
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, retried.StatusCode);
            Assert.Inconclusive("The sandbox refused to book an appointment: " + refusal.Reason);
        }
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        var booking = (await booked.Content.ReadFromJsonAsync<Booking>(Json))!;
        Assert.AreEqual(start, booking.StartTime);

        // the same instant written in UTC is the same booking
        var retry = await shopper.PostAsJsonAsync("api/studio/appointment-bookings",
            new { sessionTypeId = typeId, startTime = start!.Value.ToUniversalTime() });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode, await retry.Content.ReadAsStringAsync());
        Assert.AreEqual(booking.BookingId, (await retry.Content.ReadFromJsonAsync<Booking>(Json))!.BookingId);

        // a session booking id is not a class booking id
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}")).StatusCode);
        (await shopper.DeleteAsync($"api/studio/appointment-bookings/{booking.BookingId}")).EnsureSuccessStatusCode();
        (await shopper.DeleteAsync($"api/studio/appointment-bookings/{booking.BookingId}")).EnsureSuccessStatusCode();
    }
}
