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

/// <summary>These run against the real Mindbody sandbox through the app: nothing here stubs Mindbody.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private const string Shopper = "studio-tests-shopper@example.com";
    private const string Admin = "studio-tests-admin@example.com";
    private static readonly Regex WithOffset = new(@"T\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)$");

    private static HttpClient Client(string? user = Shopper, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        if (user is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetToken(user, roles));
        }

        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task StudioEndpointsRequireSignIn()
    {
        var response = await Client(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Client().GetAsync("api/studio/admin/trainers")).StatusCode);
        var post = await Client().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = Shopper, classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorSeesEveryTrainer()
    {
        var response = await Client(Admin, "Administrators").GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        foreach (var name in new[] { "email", "mobilePhone", "homePhone", "workPhone", "address", "city", "state", "postalCode" })
        {
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), $"trainer lacks {name}");
        }
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndSevenDaysWithOffsets()
    {
        var response = await Client().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await Json(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(WithOffset.IsMatch(start), start);
            Assert.IsTrue(WithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) >= DateTimeOffset.Parse(start));
        }

        var first = DateTimeOffset.Parse(classes[0].GetProperty("startTime").GetString()!);
        var last = DateTimeOffset.Parse(classes[^1].GetProperty("startTime").GetString()!);
        Assert.IsTrue(last - first < TimeSpan.FromDays(9));
    }

    [TestMethod]
    public async Task ClassRangesAreValidated()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Client().GetAsync("api/studio/classes?from=2026-12-20&to=2026-12-10")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Client().GetAsync("api/studio/classes?from=2026-01-01&to=2026-12-31")).StatusCode);
    }

    [TestMethod]
    public async Task SessionTimesCoverEveryDayWithOffsets()
    {
        var from = DateTime.Today.AddDays(2);
        var to = from.AddDays(2);
        var response = await Client().GetAsync($"api/studio/slots?sessionTypeId=4&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        Assert.AreEqual(3, slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count());
        Assert.IsTrue(slots.All(s => WithOffset.IsMatch(s.GetProperty("startTime").GetString()!) && WithOffset.IsMatch(s.GetProperty("endTime").GetString()!)));
    }

    [TestMethod]
    public async Task SessionTimesRejectBadInput()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Client().GetAsync("api/studio/slots?from=2026-12-14&to=2026-12-15")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Client().GetAsync("api/studio/slots?sessionTypeId=999999&from=2026-12-14&to=2026-12-15")).StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var newShopper = "studio-tests-new-" + Guid.NewGuid().ToString("N")[..8] + "@example.com";
        var response = await Client(newShopper).PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "birthDate");
    }

    [TestMethod]
    public async Task BookingAClassIsRepeatSafeAndCancellable()
    {
        var shopper = Client();
        var day = DateTime.Today.AddDays(4).ToString("yyyy-MM-dd");
        var listing = await Json(await shopper.GetAsync($"api/studio/classes?from={day}&to={day}"));
        var classId = listing.GetProperty("classes")[0].GetProperty("id").GetInt32();
        var body = new
        {
            classId,
            homeLocationId = 1,
            firstName = "Studio",
            lastName = "Tester",
            addressLine1 = "1 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            birthDate = "1990-05-17",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };

        // the same request arriving together, then once more: one booking, every answer a success
        var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => shopper.PostAsJsonAsync("api/studio/class-bookings", body)));
        foreach (var a in answers) Assert.AreEqual(HttpStatusCode.OK, a.StatusCode, await a.Content.ReadAsStringAsync());
        var ids = (await Task.WhenAll(answers.Select(async a => (await Json(a)).GetProperty("bookingId").GetString()))).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(ids[0], (await Json(again)).GetProperty("bookingId").GetString());

        // someone else cannot cancel it
        var other = await Client("studio-tests-other@example.com").DeleteAsync($"api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        // the owner cancels, and a resend of the cancel is a success too
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{ids[0]}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{ids[0]}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/class-bookings/7")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/appointment-bookings/7")).StatusCode);
    }

    [TestMethod]
    public async Task AdministratorCannotBookAShopperWithoutAStudioClient()
    {
        var unknown = "nobody-" + Guid.NewGuid().ToString("N")[..6] + "@example.com";
        var response = await Client(Admin, "Administrators").PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = unknown, classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AppointmentForAnUnknownSessionTypeIsRefusedWithAReason()
    {
        var response = await Client().PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 999999, startTime = "2026-12-20T08:00:00-08:00" });
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
    }
}
