using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// End-to-end tests of the studio endpoints against the real Mindbody sandbox (settings come from user-secrets or the
/// MINDBODY_* environment variables). Nothing here stubs Mindbody. The sandbox site is shared, so every run uses new
/// client names and never asserts on pre-existing data.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string Token(string userName, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, userName) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)),
                SecurityAlgorithms.HmacSha256Signature)
        });
        return handler.WriteToken(token);
    }

    private static HttpClient ClientFor(string userName, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userName, roles));
        return client;
    }

    private static HttpClient Shopper(string? userName = null) =>
        ClientFor(userName ?? $"shopper-{Guid.NewGuid():N}@example.com");

    private static HttpClient FrontDesk() => ClientFor("frontdesk@example.com", "Administrators");

    private static object NewClientDetails() => new
    {
        homeLocationId = 1,
        firstName = "Studio",
        lastName = "Test" + Guid.NewGuid().ToString("N")[..8],
        streetAddress = "870 Broad St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055551234",
        referredBy = "Google"
    };

    private static Dictionary<string, object?> Merge(object details, object extra)
    {
        var d = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(details, Json), Json)!;
        foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(extra, Json), Json)!)
            d[k] = v;
        return d;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static void AssertIsoWithOffset(string value)
    {
        Assert.IsTrue(DateTimeOffset.TryParse(value, out _), $"'{value}' is not a date-time");
        StringAssert.Matches(value, new System.Text.RegularExpressions.Regex(@"T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$"));
    }

    // ---------------------------------------------------------------- auth

    [TestMethod]
    public async Task StudioEndpointsRequireAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task StaffFeaturesAreForAdministratorsOnly()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---------------------------------------------------------------- classes

    [TestMethod]
    public async Task ListsClassesWithIsoTimesAndOffsetsForTheDefaultRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await ReadAsync(response)).EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox has classes in the next 7 days");

        foreach (var c in classes)
        {
            AssertIsoWithOffset(c.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(c.GetProperty("endTime").GetDateTimeOffset() > c.GetProperty("startTime").GetDateTimeOffset());
            Assert.IsTrue(c.GetProperty("startTime").GetDateTimeOffset() > DateTimeOffset.UtcNow, "only classes that can still be attended");
        }
    }

    [TestMethod]
    public async Task ClassRangeIsHonouredAndValidated()
    {
        var shopper = Shopper();
        var day = DateTime.UtcNow.Date.AddDays(10).ToString("yyyy-MM-dd");
        var response = await shopper.GetAsync($"api/studio/classes?from={day}&to={day}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        foreach (var c in (await ReadAsync(response)).EnumerateArray())
            Assert.AreEqual(day, c.GetProperty("startTime").GetString()![..10]);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/classes?from=nonsense")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/classes?from=2030-02-01&to=2030-01-01")).StatusCode);
    }

    // ---------------------------------------------------------------- session times

    [TestMethod]
    public async Task ListsSessionTimesForEachDay()
    {
        var shopper = Shopper();
        var from = DateTime.UtcNow.Date.AddDays(14);
        var to = from.AddDays(1);
        var response = await shopper.GetAsync($"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await ReadAsync(response)).EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        Assert.AreEqual(2, days.Count, "times are listed for each day of the range");
        foreach (var s in slots)
        {
            AssertIsoWithOffset(s.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(s.GetProperty("endTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(60), s.GetProperty("endTime").GetDateTimeOffset() - s.GetProperty("startTime").GetDateTimeOffset());
        }
    }

    [TestMethod]
    public async Task SessionTimesValidateTheirInput()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots?sessionTypeId=200")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-01-01&to=2030-01-02")).StatusCode);
    }

    // ---------------------------------------------------------------- trainers

    [TestMethod]
    public async Task FrontDeskSeesEveryTrainerWithContactDetails()
    {
        var response = await FrontDesk().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await ReadAsync(response)).EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 100, "all pages are returned, not just the first 100");
        foreach (var field in new[] { "email", "mobilePhone", "homePhone", "workPhone", "address", "city", "state", "postalCode" })
            Assert.IsTrue(trainers[0].TryGetProperty(field, out _), field);
    }

    // ---------------------------------------------------------------- booking and cancelling

    private static async Task<int> PickClassAsync(HttpClient client)
    {
        var from = DateTime.UtcNow.Date.AddDays(1).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.Date.AddDays(6).ToString("yyyy-MM-dd");
        var classes = (await ReadAsync(await client.GetAsync($"api/studio/classes?from={from}&to={to}"))).EnumerateArray()
            .Where(c => c.GetProperty("spotsLeft").GetInt32() > 3)
            .OrderByDescending(c => c.GetProperty("startTime").GetDateTimeOffset()).ToList();
        Assert.IsTrue(classes.Count > 0, "no bookable class in the sandbox");
        // Different runs pick different classes so they do not fill one up.
        return classes[Random.Shared.Next(classes.Count)].GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var shopper = Shopper();
        var classId = await PickClassAsync(shopper);
        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains((await ReadAsync(response)).GetProperty("Message").GetString(), "dateOfBirth");

        var bad = Merge(NewClientDetails(), new { classId, referredBy = "carrier pigeon" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await shopper.PostAsJsonAsync("api/studio/class-bookings", bad)).StatusCode);
        var badLocation = Merge(NewClientDetails(), new { classId, homeLocationId = 987654 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await shopper.PostAsJsonAsync("api/studio/class-bookings", badLocation)).StatusCode);
    }

    [TestMethod]
    public async Task BookingAClassIsSafeToRepeatAndCancelIsSafeToRepeat()
    {
        var user = $"shopper-{Guid.NewGuid():N}@example.com";
        var shopper = Shopper(user);
        var classId = await PickClassAsync(shopper);
        var body = Merge(NewClientDetails(), new { classId });

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await ReadAsync(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(classId, booking.GetProperty("classId").GetInt32());
        AssertIsoWithOffset(booking.GetProperty("startTime").GetString()!);

        // The app resends when it gets no answer: the same booking comes back as a success, not a second booking.
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(bookingId, (await ReadAsync(again)).GetProperty("bookingId").GetInt64());

        // Someone else cannot cancel it.
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // The owner can, and a repeated cancel is still a success.
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task ConcurrentIdenticalBookingsMakeOneBooking()
    {
        var shopper = Shopper();
        var classId = await PickClassAsync(shopper);
        var body = Merge(NewClientDetails(), new { classId });

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => shopper.PostAsJsonAsync("api/studio/class-bookings", body)));
        foreach (var r in responses)
            Assert.IsTrue(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var ids = new List<long>();
        foreach (var r in responses)
            ids.Add((await ReadAsync(r)).GetProperty("bookingId").GetInt64());
        Assert.AreEqual(1, ids.Distinct().Count(), "the same booking is returned to every caller");
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));

        await shopper.DeleteAsync($"api/studio/class-bookings/{ids[0]}");
    }

    [TestMethod]
    public async Task BookingAnUnknownClassIsRefusedWithAReason()
    {
        var shopper = Shopper();
        var body = Merge(NewClientDetails(), new { classId = 987654321 });
        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await ReadAsync(response)).GetProperty("Message").GetString()));
    }

    [TestMethod]
    public async Task FrontDeskPlacesAShopperInAClassAndTheShopperCancels()
    {
        var user = $"shopper-{Guid.NewGuid():N}@example.com";
        var shopper = Shopper(user);
        var firstClass = await PickClassAsync(shopper);

        // The shopper must be a studio client first (created by their own first booking).
        var own = await shopper.PostAsJsonAsync("api/studio/class-bookings", Merge(NewClientDetails(), new { classId = firstClass }));
        Assert.IsTrue(own.IsSuccessStatusCode, await own.Content.ReadAsStringAsync());
        var ownId = (await ReadAsync(own)).GetProperty("bookingId").GetInt64();

        var desk = FrontDesk();
        var other = await PickClassAsync(shopper);
        while (other == firstClass)
            other = await PickClassAsync(shopper);

        var placed = await desk.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = user, classId = other });
        Assert.IsTrue(placed.IsSuccessStatusCode, await placed.Content.ReadAsStringAsync());
        var placedId = (await ReadAsync(placed)).GetProperty("bookingId").GetInt64();

        Assert.AreEqual(HttpStatusCode.NotFound,
            (await desk.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = $"nobody-{Guid.NewGuid():N}@example.com", classId = other })).StatusCode);

        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{placedId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{ownId}")).StatusCode);
    }

    [TestMethod]
    public async Task BooksAndCancelsAOneToOneSession()
    {
        var shopper = Shopper();
        // A slot far enough ahead that the trainer's availability is published; find one that is actually bookable.
        var from = DateTime.UtcNow.Date.AddDays(7);
        var slots = (await ReadAsync(await shopper.GetAsync(
            $"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={from.AddDays(2):yyyy-MM-dd}"))).EnumerateArray().ToList();

        JsonElement? booked = null;
        foreach (var slot in slots)
        {
            var body = Merge(NewClientDetails(), new { sessionTypeId = 200, startTime = slot.GetProperty("startTime").GetString() });
            var response = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", body);
            if (response.StatusCode == HttpStatusCode.Created)
            {
                booked = await ReadAsync(response);
                var again = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 200, startTime = slot.GetProperty("startTime").GetString() });
                Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
                Assert.AreEqual(booked.Value.GetProperty("bookingId").GetInt64(), (await ReadAsync(again)).GetProperty("bookingId").GetInt64());
                Assert.AreEqual(slot.GetProperty("startTime").GetDateTimeOffset(), booked.Value.GetProperty("startTime").GetDateTimeOffset());
                break;
            }
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, "a slot without a free trainer is a 409 with a reason");
        }

        Assert.IsNotNull(booked, "no bookable one-to-one session was found in the sandbox");
        var id = booked.Value.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
    }

    [TestMethod]
    public async Task SessionTimeThatIsNotOfferedIsRefused()
    {
        var shopper = Shopper();
        var start = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(8).AddHours(15).AddMinutes(10), TimeSpan.Zero);
        var body = Merge(NewClientDetails(), new { sessionTypeId = 200, startTime = start.ToString("O") });
        var response = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", body);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
    }
}
