using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox: credentials come from dotnet user-secrets (Mindbody: section).</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static WebApplicationFactory<Program> _app = null!;

    [ClassInitialize]
    public static void Init(TestContext _) => _app = new WebApplicationFactory<Program>();

    [ClassCleanup]
    public static void Cleanup() => _app.Dispose();

    private static HttpClient As(string userName, params string[] roles)
    {
        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName, roles));
        return client;
    }

    private static async Task<string> NewShopperAsync()
    {
        using var scope = _app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var name = $"shopper{Guid.NewGuid():N}@example.com";
        var result = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, "Pass@word1");
        Assert.IsTrue(result.Succeeded, string.Join(",", result.Errors.Select(e => e.Description)));
        return name;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task RequiresSignIn()
    {
        var response = await _app.CreateClient().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var response = await As("someone@example.com").GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await ReadAsync(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        var pattern = new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)$");
        foreach (var c in classes)
        {
            foreach (var field in new[] { "startTime", "endTime" })
            {
                StringAssert.Matches(c.GetProperty(field).GetString()!, pattern);
            }
        }
    }

    [TestMethod]
    public async Task RejectsBackwardsClassRange()
    {
        var response = await As("someone@example.com").GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsSessionTimesForEachDay()
    {
        var from = DateTime.UtcNow.Date.AddDays(2);
        var client = _app.Services.GetRequiredService<MindbodyPublicApiClient>();
        var settings = _app.Services.GetRequiredService<IOptions<MindbodySettings>>().Value;
        var token = await _app.Services.GetRequiredService<StaffTokenProvider>().GetAsync(default);
        var types = await client.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
        { SiteId = settings.SiteId!, Authorization = token, RequestOnlineOnly = true });
        MindbodyPublicApi.Models.SessionType? type = null;
        foreach (var candidate in types.SessionTypes!.Where(t => t.DefaultTimeLength > 0))
        {
            var times = await client.AppointmentApi.GetActiveSessionTimes(new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            { SiteId = settings.SiteId!, Authorization = token, RequestSessionTypeIds = [candidate.Id!.Value] });
            if (times.SessionTypeActiveSessionTimes?.Any(t => t.SessionTypeId == candidate.Id && t.ActiveSessionTimes?.Count > 0) == true)
            {
                type = candidate;
                break;
            }
        }

        Assert.IsNotNull(type, "the sandbox has no session type with start times");
        var response = await As("someone@example.com").GetAsync($"api/studio/slots?sessionTypeId={type.Id}&from={from:yyyy-MM-dd}&to={from.AddDays(1):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await ReadAsync(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).DateTime.Date).Distinct().Count();
        Assert.AreEqual(2, days);
        var first = slots[0];
        Assert.AreEqual(TimeSpan.FromMinutes(type.DefaultTimeLength!.Value),
            DateTimeOffset.Parse(first.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!));
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await As("someone@example.com").GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await As("admin@example.com", "Administrators").GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.IsTrue((await ReadAsync(response)).GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task ClassBookingLifecycle()
    {
        var user = await NewShopperAsync();
        var shopper = As(user);
        var listed = await ReadAsync(await shopper.GetAsync("api/studio/classes"));
        var target = listed.GetProperty("classes").EnumerateArray().First(c => c.GetProperty("locationId").ValueKind == JsonValueKind.Number);
        var classId = target.GetProperty("classId").GetInt32();
        var locationId = target.GetProperty("locationId").GetInt32();

        var client = _app.Services.GetRequiredService<MindbodyPublicApiClient>();
        var settings = _app.Services.GetRequiredService<IOptions<MindbodySettings>>().Value;
        var token = await _app.Services.GetRequiredService<StaffTokenProvider>().GetAsync(default);
        var referrals = await client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = settings.SiteId!, Authorization = token });

        // first booking without profile details is refused with a reason
        var refused = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "homeLocationId");

        var profile = new
        {
            classId, firstName = "Test", lastName = "Shopper" + Guid.NewGuid().ToString("N")[..8], homeLocationId = locationId,
            addressLine1 = "1 Main Street", city = "San Luis Obispo", state = "CA", postalCode = "93401",
            birthDate = "1990-05-17", mobilePhone = "8055550100", referredBy = referrals.ReferralTypes!.First(),
        };
        var booked = await shopper.PostAsJsonAsync("api/studio/class-bookings", profile);
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        var bookingId = (await ReadAsync(booked)).GetProperty("bookingId").GetInt64();

        // the app resends: still a success, same booking
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        var againBody = await ReadAsync(again);
        Assert.AreEqual(bookingId, againBody.GetProperty("bookingId").GetInt64());
        Assert.IsTrue(againBody.GetProperty("alreadyBooked").GetBoolean());

        // someone else cannot cancel it
        var other = await NewShopperAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, (await As(other).DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        var cancelled = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync());
        var cancelledAgain = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelledAgain.StatusCode, await cancelledAgain.Content.ReadAsStringAsync());

        // admin places the shopper again, in any class
        var admin = As("admin@example.com", "Administrators");
        var placed = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { userName = user, classId });
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var placedId = (await ReadAsync(placed)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{placedId}")).StatusCode);

        // shoppers cannot use the admin route
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { userName = user, classId })).StatusCode);
    }

    [TestMethod]
    public async Task AppointmentBookingLifecycle()
    {
        var user = await NewShopperAsync();
        var shopper = As(user);
        var client = _app.Services.GetRequiredService<MindbodyPublicApiClient>();
        var settings = _app.Services.GetRequiredService<IOptions<MindbodySettings>>().Value;
        var token = await _app.Services.GetRequiredService<StaffTokenProvider>().GetAsync(default);
        var listed = await ReadAsync(await shopper.GetAsync("api/studio/classes"));
        var first = listed.GetProperty("classes").EnumerateArray().First();
        var offset = DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!).Offset;
        var locationId = first.GetProperty("locationId").GetInt32();

        var types = await client.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
        { SiteId = settings.SiteId!, Authorization = token, RequestOnlineOnly = true });
        MindbodyPublicApi.Models.Availability? slot = null;
        int typeId = 0;
        DateTime activeStart = default;
        foreach (var t in types.SessionTypes!.Where(t => t.DefaultTimeLength > 0))
        {
            var items = await client.AppointmentApi.GetBookableItems(new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = settings.SiteId!, Authorization = token, RequestSessionTypeIds = [t.Id!.Value],
                RequestStartDate = DateTimeOffset.UtcNow.Date.AddDays(3).AddHours(12), RequestEndDate = DateTimeOffset.UtcNow.Date.AddDays(3).AddHours(12),
            });
            var times = await client.AppointmentApi.GetActiveSessionTimes(new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            { SiteId = settings.SiteId!, Authorization = token, RequestSessionTypeIds = [t.Id!.Value] });
            var active = times.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == t.Id)?.ActiveSessionTimes?.Select(x => TimeSpan.Parse(x)).ToList() ?? [];
            foreach (var a in items.Availabilities ?? [])
            {
                if (a.Staff?.Id == null || a.Location?.Id == null) continue;
                var pick = active.Where(x => x >= a.StartDateTime!.Value.TimeOfDay && x <= a.BookableEndDateTime!.Value.TimeOfDay).Cast<TimeSpan?>().FirstOrDefault();
                if (pick is null) continue;
                slot = a;
                activeStart = a.StartDateTime!.Value.Date + pick.Value;
                break;
            }

            if (slot is not null) { typeId = t.Id!.Value; break; }
        }

        Assert.IsNotNull(slot, "the sandbox has no bookable appointment three days out");
        var wall = slot.StartDateTime!.Value.DateTime;
        var start = new DateTimeOffset(activeStart, slot.StartDateTime!.Value.Offset);
        var referrals = await client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = settings.SiteId!, Authorization = token });
        var profile = new
        {
            sessionTypeId = typeId, startTime = start, staffId = slot.Staff!.Id, firstName = "Test",
            lastName = "Appt" + Guid.NewGuid().ToString("N")[..8], homeLocationId = slot.Location!.Id,
            addressLine1 = "1 Main Street", city = "San Luis Obispo", state = "CA", postalCode = "93401",
            birthDate = "1990-05-17", mobilePhone = "8055550100", referredBy = referrals.ReferralTypes!.First(),
        };
        var booked = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", profile);
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        var bookingId = (await ReadAsync(booked)).GetProperty("bookingId").GetInt64();

        var again = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = typeId, startTime = start, staffId = slot.Staff.Id });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await ReadAsync(again)).GetProperty("bookingId").GetInt64());

        var other = await NewShopperAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, (await As(other).DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
        var cancelled = await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }
}
