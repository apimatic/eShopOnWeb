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
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// End-to-end tests against the Mindbody sandbox: nothing here stubs a Mindbody answer.
/// They need the Mindbody settings (user-secrets on src/PublicApi, or Mindbody__* environment variables).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    /// <summary>An app with its own empty identity store, so a test starts with shoppers that are not studio clients yet.</summary>
    internal static WebApplicationFactory<Program> NewIsolatedApp(Action<IServiceCollection>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            var name = "Identity-" + Guid.NewGuid();
            services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase(name));
            configure?.Invoke(services);
        }));

    internal static HttpClient ClientFor(WebApplicationFactory<Program> app, string token)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => ClientFor(ProgramTest.Application, ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => ClientFor(ProgramTest.Application, ApiTokenHelper.GetAdminUserToken());

    internal static object Profile(string tag) => new
    {
        homeLocationId = 1,
        firstName = "Test",
        lastName = $"Shopper{tag}{Guid.NewGuid():N}".Substring(0, 24),
        addressLine1 = "4051 S Broad St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        birthDate = "1990-05-17",
        mobilePhone = "8055551234",
        referredBy = "Google",
    };

    internal static Dictionary<string, object?> WithProfile(object body, object profile)
    {
        var d = JsonSerializer.SerializeToElement(body).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        foreach (var p in JsonSerializer.SerializeToElement(profile).EnumerateObject()) d[p.Name] = p.Value;
        return d;
    }

    internal static async Task<JsonElement> JsonOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<List<JsonElement>> ClassesAsync(HttpClient client)
    {
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return (await JsonOf(response)).GetProperty("classes").EnumerateArray().ToList();
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonOf(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes this week");

        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), $"startTime '{start}' must carry its UTC offset");
            Assert.IsTrue(IsoWithOffset.IsMatch(end), $"endTime '{end}' must carry its UTC offset");
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow.AddMinutes(-1), "classes already started cannot be attended");
        }
    }

    [TestMethod]
    public async Task ClassesRangeIsCheckedWithAReason()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2026-12-10&to=2026-12-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");

        var tooWide = await Shopper().GetAsync("api/studio/classes?from=2026-12-01&to=2027-06-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, tooWide.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRangeWithOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=23&from=2027-03-13&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await JsonOf(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);

        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).DateTime.Date).Distinct().ToList();
        Assert.AreEqual(3, days.Count, "each day between the two dates has times");
        foreach (var s in slots)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!));
        }

        // The studio is in America/Los_Angeles: clocks go forward on 2027-03-14, and the offsets must show it.
        var offsets = slots.Select(s => s.GetProperty("startTime").GetString()!.Substring(19)).Distinct().OrderBy(x => x).ToList();
        CollectionAssert.AreEqual(new[] { "-07:00", "-08:00" }, offsets);
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndAValidRange()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/slots?from=2027-01-01&to=2027-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/slots?sessionTypeId=23&from=2027-01-03&to=2027-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().GetAsync("api/studio/slots?sessionTypeId=4&from=2027-01-01&to=2027-01-02")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnlyAndComeInFull()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonOf(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.AreEqual(body.GetProperty("total").GetInt32(), trainers.Count);
        Assert.IsTrue(trainers.Count > 100, "the studio has more trainers than one page of the studio system holds");
        Assert.AreEqual(trainers.Count, trainers.Select(t => t.GetProperty("id").GetInt64()).Distinct().Count());
        foreach (var field in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(trainers[0].TryGetProperty(field, out _), $"contact detail '{field}' is part of the answer");
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var classes = await ClassesAsync(Shopper());
        var id = classes.Last().GetProperty("id").GetInt32();
        // A user that is not a studio client yet and sends no details.
        using var app = NewIsolatedApp();
        var response = await ClientFor(app, ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/studio/class-bookings", new { classId = id });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "birthDate");
    }

    [TestMethod]
    public async Task ABookingCanBeRepeatedAndCancelled()
    {
        using var app = NewIsolatedApp();
        var shopper = ClientFor(app, ApiTokenHelper.GetNormalUserToken());
        var classes = await ClassesAsync(shopper);
        var target = classes.Last(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Null || c.GetProperty("spotsLeft").GetInt32() > 3);
        var body = WithProfile(new { classId = target.GetProperty("id").GetInt32() }, Profile("A"));

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await JsonOf(first);
        var bookingId = booking.GetProperty("bookingId").GetString()!;
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));

        // The mobile app sends it again when it hears nothing: still a success, and the same booking.
        var repeat = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(bookingId, (await JsonOf(repeat)).GetProperty("bookingId").GetString());

        // A booking belongs to its shopper.
        var other = await ClientFor(app, ApiTokenHelper.GetAdminUserToken()).DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NoContent, cancel.StatusCode);
        var cancelAgain = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NoContent, cancelAgain.StatusCode);
    }

    [TestMethod]
    public async Task RepeatsSentAtTheSameTimeBookOnce()
    {
        using var app = NewIsolatedApp();
        var shopper = ClientFor(app, ApiTokenHelper.GetNormalUserToken());
        var classes = await ClassesAsync(shopper);
        var target = classes.First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Null || c.GetProperty("spotsLeft").GetInt32() > 3);
        var body = WithProfile(new { classId = target.GetProperty("id").GetInt32() }, Profile("C"));

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => shopper.PostAsJsonAsync("api/studio/class-bookings", body)));
        foreach (var r in responses) Assert.IsTrue(r.IsSuccessStatusCode, $"every answer is a success, got {(int)r.StatusCode}");
        var ids = new HashSet<string?>();
        foreach (var r in responses) ids.Add((await JsonOf(r)).GetProperty("bookingId").GetString());
        Assert.AreEqual(1, ids.Count, "one booking, however many times the request arrived");
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));

        await shopper.DeleteAsync($"api/studio/class-bookings/{ids.Single()}");
    }

    [TestMethod]
    public async Task AdministratorPlacesAShopperInAnyClassOnceTheyHaveAProfile()
    {
        using var app = NewIsolatedApp();
        var shopper = ClientFor(app, ApiTokenHelper.GetNormalUserToken());
        var admin = ClientFor(app, ApiTokenHelper.GetAdminUserToken());
        var classes = await ClassesAsync(shopper);
        var ids = classes.Select(c => c.GetProperty("id").GetInt32()).ToList();

        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "demouser@microsoft.com", classId = ids[0] })).StatusCode);

        var noProfile = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "demouser@microsoft.com", classId = ids[0] });
        Assert.AreEqual(HttpStatusCode.Conflict, noProfile.StatusCode);

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", WithProfile(new { classId = ids[^1] }, Profile("D")));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());

        var placed = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "demouser@microsoft.com", classId = ids[0] });
        Assert.AreEqual(HttpStatusCode.Created, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var bookingId = (await JsonOf(placed)).GetProperty("bookingId").GetString();
        await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        await shopper.DeleteAsync($"api/studio/class-bookings/{(await JsonOf(first)).GetProperty("bookingId").GetString()}");

        var missing = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "demouser@microsoft.com", classId = 999999999 });
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [TestMethod]
    public async Task AppointmentOutsideTheGridOrOfTheWrongTypeIsRefusedWithAReason()
    {
        using var app = NewIsolatedApp();
        var shopper = ClientFor(app, ApiTokenHelper.GetNormalUserToken());
        var day = DateTimeOffset.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var profile = Profile("G");
        var offGrid = await shopper.PostAsJsonAsync("api/studio/appointment-bookings",
            WithProfile(new { sessionTypeId = 23, locationId = 1, startTime = day + "T10:10:00-08:00" }, profile));
        Assert.AreEqual(HttpStatusCode.BadRequest, offGrid.StatusCode);
        StringAssert.Contains(await offGrid.Content.ReadAsStringAsync(), "can start");
        var wrongType = await shopper.PostAsJsonAsync("api/studio/appointment-bookings",
            WithProfile(new { sessionTypeId = 4, locationId = 1, startTime = day + "T10:00:00-08:00" }, profile));
        Assert.AreEqual(HttpStatusCode.NotFound, wrongType.StatusCode);
    }
}
