using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The studio endpoints against the Mindbody sandbox (settings from the MINDBODY_* environment variables). Nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // an ISO-8601 date-time that carries its UTC offset
    private static readonly Regex WithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private const string NewClient =
        "\"newClient\":{\"firstName\":\"Demo\",\"lastName\":\"Shopper\",\"addressLine1\":\"1 Main St\",\"city\":\"Springfield\",\"state\":\"CA\"," +
        "\"postalCode\":\"93401\",\"birthDate\":\"1990-05-06\",\"mobilePhone\":\"5551234567\",\"referredBy\":\"Google\",\"homeLocationId\":1}";

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Operator() => Client(ApiTokenHelper.GetAdminUserToken());

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task ClassesNeedASignedInShopper()
    {
        var response = await Client(null).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7DaysWithOffsets()
    {
        var response = await Shopper().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Body(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next 8 days");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(WithOffset.IsMatch(start), start);
            Assert.IsTrue(WithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow, "only classes still ahead are offered");
        }
        var starts = classes.Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!)).ToList();
        CollectionAssert.AreEqual(starts.OrderBy(s => s).ToList(), starts);
    }

    [TestMethod]
    public async Task ClassesForOneDayStayOnThatDay()
    {
        var day = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await Shopper().GetAsync($"/api/studio/classes?from={day}&to={day}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await Body(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
            Assert.AreEqual(day, c.GetProperty("startTime").GetString()![..10]);
    }

    [TestMethod]
    public async Task ClassesRefuseAnInvertedRangeWithAReason()
    {
        var response = await Shopper().GetAsync("/api/studio/classes?from=2026-12-10&to=2026-12-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains((await Body(response)).GetProperty("Message").GetString(), "'to'");
    }

    [TestMethod]
    public async Task SlotsListEveryGridTimeOfEachDayWithOffsets()
    {
        var response = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=23&from=2026-12-08&to=2026-12-09");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Body(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0 && slots.Count % 2 == 0, "the same grid on both days");
        foreach (var s in slots)
        {
            Assert.IsTrue(WithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.IsTrue(WithOffset.IsMatch(s.GetProperty("endTime").GetString()!));
        }
        Assert.AreEqual("2026-12-08", slots.First().GetProperty("startTime").GetString()![..10]);
        Assert.AreEqual("2026-12-09", slots.Last().GetProperty("startTime").GetString()![..10]);
    }

    [TestMethod]
    public async Task SlotsRefuseAClassSessionTypeAndAnUnknownOne()
    {
        var notOneToOne = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=9&from=2026-12-08&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.BadRequest, notOneToOne.StatusCode);
        var unknown = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=999999&from=2026-12-08&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForOperatorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Client(null).GetAsync("/api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("/api/studio/admin/trainers")).StatusCode);

        var response = await Operator().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Body(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        foreach (var name in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), $"contact field {name}");
    }

    [TestMethod]
    public async Task AdminBookingIsForOperatorsAndNeedsAStudioProfile()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().PostAsync("/api/studio/admin/class-bookings", Json("{\"shopper\":\"a@b.c\",\"classId\":1}"))).StatusCode);
        var unknownShopper = await Operator().PostAsync("/api/studio/admin/class-bookings", Json("{\"shopper\":\"never-booked@example.com\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.NotFound, unknownShopper.StatusCode);
    }

    [TestMethod]
    public async Task AFirstBookingWithoutTheClientDetailsIsRefusedWithTheMissingFields()
    {
        var classId = await FirstOfferedClassId(5);
        var response = await Client(ApiTokenHelperFor("someone-new@example.com")).PostAsync("/api/studio/class-bookings", Json($"{{\"classId\":{classId}}}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var message = (await Body(response)).GetProperty("Message").GetString();
        StringAssert.Contains(message, "birthDate");
        StringAssert.Contains(message, "homeLocationId");
    }

    [TestMethod]
    public async Task BookingAClassTwiceAtOnceGivesOneBookingAndCancellingIsRepeatable()
    {
        var classId = await FirstOfferedClassId(6);
        var shopper = Shopper();
        var body = $"{{\"classId\":{classId},{NewClient}}}";

        var both = await Task.WhenAll(
            shopper.PostAsync("/api/studio/class-bookings", Json(body)),
            shopper.PostAsync("/api/studio/class-bookings", Json(body)));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var first = await Body(both[0]);
        var second = await Body(both[1]);
        Assert.AreEqual(first.GetProperty("bookingId").GetInt64(), second.GetProperty("bookingId").GetInt64());
        Assert.IsTrue(WithOffset.IsMatch(first.GetProperty("startTime").GetString()!));
        var bookingId = first.GetProperty("bookingId").GetInt64();

        // a request sent again after it succeeded gets the same answer
        var again = await shopper.PostAsync("/api/studio/class-bookings", Json(body));
        Assert.AreEqual(bookingId, (await Body(again)).GetProperty("bookingId").GetInt64());

        // nobody else can cancel it
        var other = Client(ApiTokenHelperFor("another-shopper@example.com"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);

        // the owner cancels it, twice at once and again afterwards: every answer is a success
        var cancels = await Task.WhenAll(
            shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}"),
            shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}"));
        foreach (var r in cancels) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task AnAppointmentNeedsATimeWithItsOffsetAndAGridTime()
    {
        var shopper = Shopper();
        var noOffset = await shopper.PostAsync("/api/studio/appointment-bookings", Json($"{{\"sessionTypeId\":23,\"startTime\":\"2026-12-09T10:00:00\",{NewClient}}}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, noOffset.StatusCode);
        var offGrid = await shopper.PostAsync("/api/studio/appointment-bookings", Json($"{{\"sessionTypeId\":23,\"startTime\":\"2026-12-09T10:10:00+05:00\",{NewClient}}}"));
        Assert.AreEqual(HttpStatusCode.Conflict, offGrid.StatusCode);
    }

    private static async Task<int> FirstOfferedClassId(int daysAhead)
    {
        var day = DateTime.UtcNow.AddDays(daysAhead).ToString("yyyy-MM-dd");
        var body = await Body(await Shopper().GetAsync($"/api/studio/classes?from={day}&to={day}"));
        return body.GetProperty("classes").EnumerateArray().First().GetProperty("id").GetInt32();
    }

    private static string ApiTokenHelperFor(string userName)
    {
        var claims = new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, userName) };
        var key = Encoding.ASCII.GetBytes(Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.JWT_SECRET_KEY);
        var descriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Subject = new System.Security.Claims.ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(key), Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256Signature),
        };
        var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }
}
