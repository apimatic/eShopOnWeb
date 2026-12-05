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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Requests.AppointmentApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the real Mindbody sandbox: the credentials come from the Mindbody: configuration section
/// (user-secrets). Nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}([+-]\d{2}:\d{2}|Z)$");
    private static WebApplicationFactory<Program> _factory = null!;

    [ClassInitialize]
    public static void Init(TestContext _) => _factory = new WebApplicationFactory<Program>();

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static HttpClient ClientFor(string? token)
    {
        var client = _factory.CreateClient();
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string NewShopper() => $"studio-test-{Guid.NewGuid():N}@example.com";

    private static object Profile() => new
    {
        homeLocationId = 1,
        firstName = "Studio",
        lastName = "Tester" + Guid.NewGuid().ToString("N")[..8],
        addressLine1 = "1 Test Street",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055550123",
        referredBy = "Google",
    };

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    // ---- reads ----

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ClientFor(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultRangeReturnsOffsetTimes()
    {
        var client = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox has upcoming classes");
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").GetString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
        }
        // the sandbox studio is on Pacific time: a December time must carry -08:00
        Assert.IsTrue(classes.All(c => !c.GetProperty("startTime").GetString()!.StartsWith("2026-12") || c.GetProperty("startTime").GetString()!.EndsWith("-08:00")));
    }

    [TestMethod]
    public async Task ClassesRejectBadRange()
    {
        var client = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2026-12-10&to=2026-12-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=nonsense")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOnEveryDay()
    {
        var client = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2026-12-07&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count >= 2);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        CollectionAssert.AreEquivalent(new[] { "2026-12-07", "2026-12-08" }, days);
        var first = slots[0];
        Assert.IsTrue(IsoWithOffset.IsMatch(first.GetProperty("startTime").GetString()!));
        Assert.IsTrue(DateTimeOffset.Parse(first.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!));
        Assert.IsTrue(first.GetProperty("startTime").GetString()!.EndsWith("-08:00"), "December in the studio's zone");
    }

    [TestMethod]
    public async Task SlotsRejectUnknownSessionTypeAndMissingDates()
    {
        var client = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2026-12-07&to=2026-12-08")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=200")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ClientFor(null).GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var text = await response.Content.ReadAsStringAsync();
        var trainers = JsonDocument.Parse(text).RootElement.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => !string.IsNullOrEmpty(t.GetProperty("email").GetString())), "contact details come back for staff");
        StringAssert.DoesNotMatch(text, new Regex("payRate|independentContractor|employment", RegexOptions.IgnoreCase));
    }

    // ---- bookings ----

    [TestMethod]
    public async Task ClassBookingLifecycle()
    {
        var shopper = NewShopper();
        var token = ApiTokenHelper.GetUserToken(shopper);
        var client = ClientFor(token);

        var list = await Json(await client.GetAsync("api/studio/classes"));
        var classes = list.GetProperty("classes").EnumerateArray().ToList();
        var classId = classes[0].GetProperty("id").GetInt32();
        var otherClassId = classes.First(c => c.GetProperty("id").GetInt32() != classId).GetProperty("id").GetInt32();

        // a first booking without the client details is refused with a reason
        var noProfile = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, noProfile.StatusCode);

        // an unknown class is refused
        var unknown = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1, profile = Profile() });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        var request = new { classId, profile = Profile() };
        var first = await client.PostAsJsonAsync("api/studio/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(bookingId > 0);
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));

        // the app resends when it hears nothing: same booking, a success status, no duplicate
        var again = await client.PostAsJsonAsync("api/studio/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // two resends at once still make one booking
        var parallel = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.PostAsJsonAsync("api/studio/class-bookings", request)));
        Assert.IsTrue(parallel.All(r => r.IsSuccessStatusCode));
        foreach (var r in parallel) Assert.AreEqual(bookingId, (await Json(r)).GetProperty("bookingId").GetInt64());

        // another shopper cannot cancel it and cannot tell it exists
        var stranger = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);

        // front desk books the same shopper into another class
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper, classId = otherClassId })).StatusCode);
        var viaAdmin = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper, classId = otherClassId });
        Assert.AreEqual(HttpStatusCode.Created, viaAdmin.StatusCode, await viaAdmin.Content.ReadAsStringAsync());
        var adminBookingId = (await Json(viaAdmin)).GetProperty("bookingId").GetInt64();
        var unknownShopper = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = NewShopper(), classId = otherClassId });
        Assert.AreEqual(HttpStatusCode.Conflict, unknownShopper.StatusCode);

        // cancel: a success, and again a success
        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        var cancelAdmin = await client.DeleteAsync($"api/studio/class-bookings/{adminBookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAdmin.StatusCode, await cancelAdmin.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task AppointmentBookingLifecycle()
    {
        var shopper = NewShopper();
        var client = ClientFor(ApiTokenHelper.GetUserToken(shopper));
        var pick = await FindBookableSlot();
        Console.WriteLine($"PICK {pick}");

        var request = new
        {
            sessionTypeId = pick.SessionTypeId,
            locationId = pick.LocationId,
            staffId = pick.StaffId,
            startTime = pick.StartTime,
            profile = Profile(),
        };

        // a time the trainer does not offer is refused
        var offTime = await client.PostAsJsonAsync("api/studio/appointment-bookings",
            new { request.sessionTypeId, request.locationId, request.staffId, startTime = "2026-12-07T03:00:00-08:00", request.profile });
        Assert.IsTrue((int)offTime.StatusCode is >= 400 and < 500, offTime.StatusCode.ToString());
        // a time without an offset is refused
        var noOffset = await client.PostAsJsonAsync("api/studio/appointment-bookings",
            new { request.sessionTypeId, request.locationId, request.staffId, startTime = "2026-12-08T10:00:00", request.profile });
        Assert.AreEqual(HttpStatusCode.BadRequest, noOffset.StatusCode);

        var first = await client.PostAsJsonAsync("api/studio/appointment-bookings", request);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(pick.StartTime, booking.GetProperty("startTime").GetString(), "the booked time reads back in the same offset form");

        var again = await client.PostAsJsonAsync("api/studio/appointment-bookings", request);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        var stranger = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);

        var cancel = await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }

    private sealed record Pick(int SessionTypeId, int LocationId, long StaffId, string StartTime);

    /// <summary>Asks the studio itself for a slot that is genuinely bookable (the app exposes no such list).</summary>
    private static async Task<Pick> FindBookableSlot()
    {
        using var scope = _factory.Services.CreateScope();
        var gateway = _factory.Services.GetRequiredService<StudioGateway>();
        var query = scope.ServiceProvider.GetRequiredService<StudioQueryService>();
        var zone = await gateway.GetSiteZoneAsync(default);
        var types = (await query.GetSessionTypesAsync(default)).Where(t => t.Type != null && t.Type.Is("Appointment") && t.Id.HasValue).ToList();
        var from = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date.AddDays(2);

        foreach (var type in types)
        {
            var increments = (await query.GetStartIncrementsAsync(type.Id!.Value, default))
                .Select(t => { StudioQueryService.TryParseTimeOfDay(t, out var tod); return tod; }).ToHashSet();
            var response = await gateway.ReadAsync((token, c) => gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [type.Id.Value],
                RequestStartDate = StudioGateway.LocalToOffset(from, zone),
                RequestEndDate = StudioGateway.LocalToOffset(from.AddDays(6), zone),
                RequestLimit = 100,
            }, cancellationToken: c), default);
            foreach (var a in response.Availabilities ?? [])
            {
                if (a.ShowPublic == false || a.Staff?.Id is null || a.Location?.Id is null || a.StartDateTime is null) continue;
                var start = TimeZoneInfo.ConvertTime(a.StartDateTime.Value, zone); // availabilities carry the studio's offset
                if (!increments.Contains(start.TimeOfDay)) continue;
                return new Pick(type.Id.Value, a.Location.Id.Value, a.Staff.Id.Value, StudioGateway.Iso(start));
            }
        }
        Assert.Fail("the sandbox offered no bookable appointment slot");
        throw new InvalidOperationException();
    }
}
