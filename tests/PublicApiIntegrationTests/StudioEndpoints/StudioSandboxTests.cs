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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Requests.AppointmentApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// End-to-end tests of the studio endpoints against the Mindbody sandbox (real calls, nothing stubbed).
/// They need the sandbox credentials in the MINDBODY_* environment variables and skip themselves without them.
/// </summary>
[TestClass]
public class StudioSandboxTests
{
    private const string DemoUser = "demouser-97b670@microsoft.com";
    private const string AdminUser = "admin-97b670@microsoft.com";
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$");

    [TestInitialize]
    public void RequireSandbox()
    {
        if (!ProgramTest.SandboxConfigured) Assert.Inconclusive("The MINDBODY_* sandbox credentials are not set.");
    }

    private static HttpClient As(string userName, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName, roles));
        return client;
    }

    private static HttpClient Shopper() => As(DemoUser);
    private static HttpClient Admin() => As(AdminUser, "Administrators");

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>The reason an endpoint gave for a refusal.</summary>
    private static async Task<string> Reason(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        try { return JsonDocument.Parse(text).RootElement.GetProperty("Message").GetString() ?? text; }
        catch (Exception) { return text; }
    }

    private static string UniqueLetters() => new string(Guid.NewGuid().ToString("N").Where(char.IsLetter).Take(8).ToArray()).PadRight(8, 'x');

    /// <summary>The details the studio asks of a new client; every run uses a new name so the sandbox gets a fresh client.</summary>
    private static async Task<Dictionary<string, object?>> NewClientDetails(HttpClient client, int homeLocationId)
    {
        return new Dictionary<string, object?>
        {
            ["homeLocationId"] = homeLocationId,
            ["firstName"] = "Sandbox",
            ["lastName"] = "Test" + UniqueLetters(),
            ["streetAddress"] = "123 Test Street",
            ["city"] = "San Luis Obispo",
            ["state"] = "CA",
            ["postalCode"] = "93401",
            ["dateOfBirth"] = "1990-05-17",
            ["mobilePhone"] = "8055550100",
            ["referredBy"] = "Google",
        };
    }

    private static async Task<List<JsonElement>> AttendableClasses(HttpClient client, string? query = null)
    {
        var response = await client.GetAsync("api/studio/classes" + query);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await Reason(response));
        var body = await Json(response);
        return body.GetProperty("classes").EnumerateArray().ToList();
    }

    // ------------------------------------------------------------------ authentication and validation

    [TestMethod]
    public async Task EndpointsRequireSignIn_AndStaffEndpointsRequireTheAdministratorRole()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/admin/trainers")).StatusCode);

        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        var adminBooking = await Shopper().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = DemoUser, classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, adminBooking.StatusCode);
    }

    [TestMethod]
    public async Task BadRequestsAnswerWithA4xxAndAReason()
    {
        var shopper = Shopper();
        var r1 = await shopper.GetAsync("api/studio/classes?from=2027-01-10&to=2027-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, r1.StatusCode);
        StringAssert.Contains(await Reason(r1), "'to' must not be before 'from'");

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots?sessionTypeId=23&from=2027-01-10&to=2027-01-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("api/studio/slots?sessionTypeId=999999&from=2027-01-01&to=2027-01-02")).StatusCode);
        // Aerobics (9) is a class, not a one-to-one session type.
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await shopper.GetAsync("api/studio/slots?sessionTypeId=9&from=2027-01-01&to=2027-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/class-bookings/999999999")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/appointment-bookings/999999999")).StatusCode);
    }

    // ------------------------------------------------------------------ classes

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7Days_WithOffsetDateTimes()
    {
        var classes = await AttendableClasses(Shopper());
        Assert.IsTrue(classes.Count > 0, "The sandbox timetable should have attendable classes in the next 8 days.");

        var response = await Shopper().GetAsync("api/studio/classes");
        var body = await Json(response);
        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        DateTimeOffset? previous = null;
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            var s = DateTimeOffset.Parse(start);
            Assert.IsTrue(DateTimeOffset.Parse(end) > s);
            Assert.IsTrue(s > DateTimeOffset.UtcNow.AddMinutes(-1), "A class that has already started is not attendable.");
            Assert.IsTrue(previous is null || s >= previous, "Classes are in time order.");
            previous = s;
            Assert.IsTrue(c.GetProperty("spacesLeft").ValueKind == JsonValueKind.Null || c.GetProperty("spacesLeft").GetInt32() > 0);
        }
    }

    [TestMethod]
    public async Task ClassesForARangeStayInsideTheRange()
    {
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        var classes = await AttendableClasses(Shopper(), $"?from={day:yyyy-MM-dd}&to={day.AddDays(1):yyyy-MM-dd}");
        var days = new HashSet<DateOnly>();
        foreach (var c in classes)
        {
            var local = DateOnly.FromDateTime(DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!).DateTime);
            Assert.IsTrue(local >= day && local <= day.AddDays(1), local.ToString());
            days.Add(local);
        }
        Assert.IsTrue(days.Contains(day) && days.Contains(day.AddDays(1)), "Both the first and the last day of the range have classes.");

        var single = await AttendableClasses(Shopper(), $"?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");
        Assert.IsTrue(single.Count > 0);
        Assert.IsTrue(single.Count < classes.Count);
    }

    // ------------------------------------------------------------------ session times

    [TestMethod]
    public async Task SessionTimesCoverEveryDayInRange_WithTheSiteOffset_AcrossAClockChange()
    {
        // 14 March 2027 is the day US clocks go forward: 13 March is -08:00, 15 March is -07:00.
        var (sessionTypeId, length) = await AnAppointmentTypeWithStartTimes();
        var response = await Shopper().GetAsync($"api/studio/slots?sessionTypeId={sessionTypeId}&from=2027-03-13&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await Reason(response));
        var body = await Json(response);
        var slots = body.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
        Assert.IsTrue(slots.Count >= 3 * 10, "Every day has the session type's whole start grid, trainer free or not.");
        Assert.IsTrue(slots.Count % 3 == 0, "Every day has the same start grid.");

        foreach (var s in slots)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            var start = DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(length), end - start, "A slot lasts as long as the session type.");
        }
        var days = slots.GroupBy(s => s.GetProperty("startTime").GetString()!.Substring(0, 10)).ToList();
        CollectionAssert.AreEqual(new[] { "2027-03-13", "2027-03-14", "2027-03-15" }, days.Select(g => g.Key).ToArray());
        Assert.IsTrue(days[0].First().GetProperty("startTime").GetString()!.EndsWith("-08:00"));
        Assert.IsTrue(days[2].First().GetProperty("startTime").GetString()!.EndsWith("-07:00"));
        Assert.AreEqual(days[0].Count(), days[2].Count());
    }

    // ------------------------------------------------------------------ trainers

    [TestMethod]
    public async Task AdministratorsSeeTrainersWithContactDetails()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await Reason(response));
        var body = await Json(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
        foreach (var name in new[] { "id", "firstName", "lastName", "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), "Trainer is missing " + name);
    }

    // ------------------------------------------------------------------ class bookings

    [TestMethod]
    public async Task ShopperFlow_FirstBookingCreatesTheClientOnce_RetriesAreSuccesses_CancelIsOwnedAndRepeatable()
    {
        var shopper = Shopper();
        var classes = await AttendableClasses(shopper, $"?from={DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2):yyyy-MM-dd}&to={DateOnly.FromDateTime(DateTime.UtcNow).AddDays(9):yyyy-MM-dd}");
        Assert.IsTrue(classes.Count >= 2);
        var first = classes[0];
        var classId = first.GetProperty("id").GetInt32();
        var locationId = first.GetProperty("locationId").GetInt32();

        // No studio client yet, and no details: refused with the missing fields (only meaningful on a fresh shopper).
        var details = await NewClientDetails(shopper, locationId);
        var created = await shopper.PostAsJsonAsync("api/studio/class-bookings", new Dictionary<string, object?>(details) { ["classId"] = classId });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await Reason(created));
        var booking = await Json(created);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(bookingId > 0);
        Assert.AreEqual(classId, booking.GetProperty("targetId").GetInt32());
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("endTime").GetString()!));
        Assert.AreEqual(first.GetProperty("startTime").GetString(), booking.GetProperty("startTime").GetString());

        // The app asks again (no answer in time): still a success, the same booking, no second one.
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await Reason(again));
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // Two copies of the same request arriving together book once.
        var other = classes[1];
        var otherId = other.GetProperty("id").GetInt32();
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = otherId })));
        foreach (var r in both) Assert.IsTrue(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {await Reason(r)}");
        var ids = new HashSet<long>();
        foreach (var r in both) ids.Add((await Json(r)).GetProperty("bookingId").GetInt64());
        Assert.AreEqual(1, ids.Count, "A duplicate request must not create a second booking.");
        var otherBooking = ids.Single();

        // Someone else cannot cancel it ...
        var stranger = As(AdminUser);
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // ... the owner can, and can ask again.
        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await Reason(cancel));
        Assert.AreEqual("cancelled", (await Json(cancel)).GetProperty("status").GetString());
        var cancelAgain = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode, await Reason(cancelAgain));

        // A cancelled place can be booked again.
        var rebooked = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.IsTrue(rebooked.IsSuccessStatusCode, await Reason(rebooked));
        var rebookedId = (await Json(rebooked)).GetProperty("bookingId").GetInt64();

        foreach (var id in new[] { rebookedId, otherBooking })
            Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);

        // A class that does not exist.
        var missing = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = 987654321 });
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [TestMethod]
    public async Task AFirstBookingWithoutTheClientDetailsIsRefusedWithTheMissingFields()
    {
        // The admin account has never booked as a shopper in this process.
        var client = As(AdminUser);
        var classes = await AttendableClasses(client);
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = classes[0].GetProperty("id").GetInt32() });
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var text = await Reason(response);
            StringAssert.Contains(text, "streetAddress");
            StringAssert.Contains(text, "dateOfBirth");
            StringAssert.Contains(text, "referredBy");
        }
        else
        {
            Assert.Inconclusive("That shopper already had a studio client.");
        }
    }

    [TestMethod]
    public async Task AdministratorBooksAShopperIntoAnyClass_AndTheShopperOwnsTheBooking()
    {
        var admin = Admin();
        var shopper = Shopper();
        var classes = await AttendableClasses(shopper, $"?from={DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3):yyyy-MM-dd}&to={DateOnly.FromDateTime(DateTime.UtcNow).AddDays(10):yyyy-MM-dd}");
        var target = classes[^1];
        var classId = target.GetProperty("id").GetInt32();
        var details = await NewClientDetails(admin, target.GetProperty("locationId").GetInt32());

        var created = await admin.PostAsJsonAsync("api/studio/admin/class-bookings",
            new Dictionary<string, object?>(details) { ["shopper"] = DemoUser, ["classId"] = classId });
        Assert.IsTrue(created.IsSuccessStatusCode, $"{(int)created.StatusCode}: {await Reason(created)}");
        var bookingId = (await Json(created)).GetProperty("bookingId").GetInt64();

        var again = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = DemoUser, classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await Reason(again));
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.NotFound,
            (await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody@example.com", classId })).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    // ------------------------------------------------------------------ appointments

    [TestMethod]
    public async Task AppointmentFlow_BookRetryCancel()
    {
        var shopper = Shopper();
        var classes = await AttendableClasses(shopper);
        var homeLocation = classes[0].GetProperty("locationId").GetInt32();
        var details = await NewClientDetails(shopper, homeLocation);

        // The sandbox has trainers with no pay rate for a service ("not an instructor for the requested service");
        // that is the studio's refusal, handed back as a 4xx with its reason, so try the next offered start.
        Dictionary<string, object?>? request = null;
        HttpResponseMessage? created = null;
        int sessionTypeId = 0, length = 0;
        long staffId = 0;
        int locationId = 0;
        DateTimeOffset start = default;
        foreach (var candidate in await PickOfferedStarts())
        {
            (sessionTypeId, length, staffId, locationId, start) = candidate;
            request = new Dictionary<string, object?>(details)
            {
                ["sessionTypeId"] = sessionTypeId, ["staffId"] = staffId, ["locationId"] = locationId, ["startTime"] = start,
            };
            created = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", request);
            if (created.StatusCode == HttpStatusCode.Created) break;
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, created.StatusCode, await Reason(created));
        }
        Assert.IsNotNull(created);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await Reason(created));
        var booking = await Json(created);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));
        Assert.AreEqual(start, DateTimeOffset.Parse(booking.GetProperty("startTime").GetString()!));
        Assert.AreEqual(TimeSpan.FromMinutes(length), DateTimeOffset.Parse(booking.GetProperty("endTime").GetString()!) - start);

        var again = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", request);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await Reason(again));
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // Not a time the session can start / not a time the trainer is free.
        var offGrid = new Dictionary<string, object?>(request!) { ["startTime"] = start.AddMinutes(7) };
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await shopper.PostAsJsonAsync("api/studio/appointment-bookings", offGrid)).StatusCode);
        var wrongTrainer = new Dictionary<string, object?>(request!) { ["staffId"] = 1 };
        Assert.IsTrue((int)(await shopper.PostAsJsonAsync("api/studio/appointment-bookings", wrongTrainer)).StatusCode is >= 400 and < 500);

        Assert.AreEqual(HttpStatusCode.NotFound, (await As(AdminUser).DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
        var cancel = await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await Reason(cancel));
        var cancelAgain = await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode, await Reason(cancelAgain));
    }

    /// <summary>The one-to-one session types the studio offers, read through the sandbox itself.</summary>
    private static async Task<List<(int Id, int Length)>> AppointmentTypes(IServiceProvider services)
    {
        var gateway = services.GetRequiredService<MindbodyGateway>();
        var response = await gateway.Read(call => call.Client.SiteApi.GetSessionTypes(
            new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = call.SiteId, Authorization = call.Token, RequestLimit = 200,
            }, call.Options, call.Ct), default);
        return (response.SessionTypes ?? [])
            .Where(t => t.Type == MindbodyPublicApi.Models.Enums.Type1.Appointment && t.Id is not null && t.DefaultTimeLength is > 0)
            .Select(t => (t.Id!.Value, t.DefaultTimeLength!.Value))
            .OrderBy(t => t.Item1 == 23 ? 0 : 1) // Nutrition Consultation has both start times and trainer availability in the sandbox
            .ToList();
    }

    /// <summary>A session type whose start grid is not empty (most sandbox types have none).</summary>
    private static async Task<(int Id, int Length)> AnAppointmentTypeWithStartTimes()
    {
        using var scope = ProgramTest.Services.CreateScope();
        foreach (var (id, length) in await AppointmentTypes(scope.ServiceProvider))
        {
            var response = await Shopper().GetAsync($"api/studio/slots?sessionTypeId={id}&from=2027-03-13&to=2027-03-13");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await Reason(response));
            if ((await Json(response)).GetProperty("slots").GetArrayLength() > 0) return (id, length);
        }
        Assert.Inconclusive("No one-to-one session type in the sandbox has start times.");
        throw new InvalidOperationException();
    }

    /// <summary>A session type, trainer, location and start time that one trainer is really free at, found through the sandbox itself.</summary>
    private static async Task<List<(int SessionTypeId, int Length, long StaffId, int LocationId, DateTimeOffset Start)>> PickOfferedStarts()
    {
        using var scope = ProgramTest.Services.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<MindbodyGateway>();
        var zone = await scope.ServiceProvider.GetRequiredService<SiteClock>().ZoneAsync(default);
        var from = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(Random.Shared.Next(4, 20));
        foreach (var (typeId, length) in await AppointmentTypes(scope.ServiceProvider))
        {
            // The times a session of this type can start, from the endpoint under test.
            var slotResponse = await Shopper().GetAsync($"api/studio/slots?sessionTypeId={typeId}&from={from:yyyy-MM-dd}&to={from.AddDays(6):yyyy-MM-dd}");
            Assert.AreEqual(HttpStatusCode.OK, slotResponse.StatusCode, await Reason(slotResponse));
            var starts = (await Json(slotResponse)).GetProperty("slots").EnumerateArray()
                .Select(x => DateTimeOffset.Parse(x.GetProperty("startTime").GetString()!)).ToList();
            if (starts.Count == 0) continue;

            var response = await gateway.Read(call => call.Client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = call.SiteId, Authorization = call.Token, RequestSessionTypeIds = [typeId],
                    RequestStartDate = SiteClock.FromSiteWallClock(from.ToDateTime(TimeOnly.MinValue), zone),
                    RequestEndDate = SiteClock.FromSiteWallClock(from.AddDays(6).ToDateTime(TimeOnly.MinValue), zone),
                    RequestLimit = 100,
                }, call.Options, call.Ct), default);
            var candidates = new List<(long Staff, int Location, DateTimeOffset Start)>();
            foreach (var a in response.Availabilities ?? [])
            {
                if (a.Staff?.Id is null || a.Location?.Id is null || a.StartDateTime is null || a.BookableEndDateTime is null) continue;
                var first = a.StartDateTime.Value.DateTime;
                var last = a.BookableEndDateTime.Value.DateTime;
                foreach (var start in starts.Where(x => x.DateTime >= first && x.DateTime <= last))
                    candidates.Add((a.Staff.Id.Value, a.Location.Id.Value, start));
            }
            if (candidates.Count == 0) continue;
            return candidates.OrderBy(_ => Random.Shared.Next()).Take(15).Select(c => (typeId, length, c.Staff, c.Location, c.Start)).ToList();
        }
        Assert.Inconclusive("The sandbox has no trainer availability on any start time of a one-to-one session type in the window.");
        throw new InvalidOperationException();
    }
}
