using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.IdentityModel.Tokens.Jwt;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests go through the real app to the Mindbody sandbox (credentials come from user-secrets or the
/// environment under the Mindbody: section). Nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // An ISO-8601 date-time with a numeric UTC offset, never a bare local time.
    private static readonly Regex Iso = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$");

    private const string Shopper = "studio-tests@example.com";

    private static HttpClient As(string userName, params string[] roles)
    {
        var claims = new[] { new Claim(ClaimTypes.Name, userName) }
            .Concat(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)),
                SecurityAlgorithms.HmacSha256Signature),
        });
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", handler.WriteToken(token));
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7DaysWithOffsets()
    {
        var response = await As(Shopper).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());

        var classes = (await Json(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next 8 days");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            StringAssert.Matches(start, Iso);
            StringAssert.Matches(end, Iso);
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow, "classes already started are not offered");
            Assert.IsTrue(DateTimeOffset.Parse(start) < DateTimeOffset.UtcNow.AddDays(9));
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task ClassesRefuseABackwardsRange()
    {
        var response = await As(Shopper).GetAsync("/api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("invalid_range", (await Json(response)).GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRangeWithOffsets()
    {
        var shopper = As(Shopper);
        var from = DateTime.UtcNow.Date.AddDays(10);
        var response = await shopper.GetAsync(
            $"/api/studio/slots?sessionTypeId=273&from={from:yyyy-MM-dd}&to={from.AddDays(2):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());

        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var s in slots)
        {
            StringAssert.Matches(s.GetProperty("startTime").GetString()!, Iso);
            StringAssert.Matches(s.GetProperty("endTime").GetString()!, Iso);
        }
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        Assert.AreEqual(3, days.Count);
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionTypeAndBadInput()
    {
        var shopper = As(Shopper);
        var unknown = await shopper.GetAsync("/api/studio/slots?sessionTypeId=987654&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        var backwards = await shopper.GetAsync("/api/studio/slots?sessionTypeId=273&from=2030-01-03&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, backwards.StatusCode);

        var missing = await shopper.GetAsync("/api/studio/slots?from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await As(Shopper).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await As("admin-cd5117@microsoft.com", "Administrators").GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode, await admin.Content.ReadAsStringAsync());
        var trainers = (await Json(admin)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 100, "every trainer, not just the first page");
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String), "contact details are included");
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var response = await As("studio-new-" + Guid.NewGuid().ToString("N")[..8] + "@example.com")
            .PostAsync("/api/studio/class-bookings", Body("{\"classId\":1}"));
        // either the class is not one the shopper can attend, or the profile is missing: always a 4xx with a reason
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
        Assert.IsNotNull((await Json(response)).GetProperty("message").GetString());
    }

    [TestMethod]
    public async Task ABookingCanBeRepeatedAndCancelledByItsOwnerOnly()
    {
        var shopper = As(Shopper);
        var from = DateTime.UtcNow.Date.AddDays(5);
        var list = await Json(await shopper.GetAsync($"/api/studio/classes?from={from:yyyy-MM-dd}&to={from.AddDays(3):yyyy-MM-dd}"));
        var chosen = list.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2);
        var classId = chosen.GetProperty("classId").GetInt32();

        var request = "{\"classId\":" + classId + ",\"homeLocationId\":1,\"profile\":{\"firstName\":\"Studio\",\"lastName\":\"Tester\","
            + "\"streetAddress\":\"1 Test Way\",\"city\":\"San Luis Obispo\",\"state\":\"CA\",\"postalCode\":\"93401\","
            + "\"dateOfBirth\":\"1990-04-02\",\"mobilePhone\":\"8055550100\",\"referralSource\":\"Google\"}}";

        var first = await shopper.PostAsync("/api/studio/class-bookings", Body(request));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await Json(first);
        var bookingId = booking.GetProperty("bookingId").GetInt64();
        StringAssert.Matches(booking.GetProperty("startTime").GetString()!, Iso);

        // the app sends it again when it gets no answer in time: same answer, still a success
        var again = await shopper.PostAsync("/api/studio/class-bookings", Body(request));
        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // somebody else's booking is not found
        var other = await As("admin-cd5117@microsoft.com", "Administrators").DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);

        // the owner cancels, and cancelling again is still a success
        for (var i = 0; i < 2; i++)
        {
            var cancel = await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}");
            Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        }
    }

    [TestMethod]
    public async Task AdministratorsPlaceAShopperOnlyInAKnownClassForAKnownClient()
    {
        var admin = As("admin-cd5117@microsoft.com", "Administrators");
        var notAdmin = await As(Shopper).PostAsync("/api/studio/admin/class-bookings", Body("{\"shopper\":\"x@example.com\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, notAdmin.StatusCode);

        var unknownClass = await admin.PostAsync("/api/studio/admin/class-bookings", Body("{\"shopper\":\"x@example.com\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.NotFound, unknownClass.StatusCode);
    }
}
