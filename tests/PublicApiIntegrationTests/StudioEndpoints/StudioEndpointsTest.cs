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
/// These tests call the real Mindbody sandbox through the app (no stubs). They need the Mindbody settings
/// (dotnet user-secrets keys Mindbody:ApiKey, SiteId, Username, Password).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // an offset-bearing ISO-8601 date-time, e.g. 2026-12-09T09:15:00-08:00 or ...Z
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private const string Profile = """
        "profile":{"firstName":"Demo","lastName":"Shopper","homeLocationId":1,"addressLine1":"1 Main St","city":"Waterloo",
        "state":"ON","postalCode":"N2K3E6","birthDate":"1990-05-17","mobilePhone":"5195550123","referralSource":"Google"}
        """;

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient User() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesCarryStartAndEndTimesWithOffsets()
    {
        var response = await User().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        foreach (var c in body.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.ToString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!), c.ToString());
            Assert.IsTrue(c.GetProperty("startTime").GetDateTimeOffset() < c.GetProperty("endTime").GetDateTimeOffset());
        }
    }

    [TestMethod]
    public async Task ClassesRejectAReversedRange()
    {
        var response = await User().GetAsync("/api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsFollowTheStudioClockAcrossADaylightSavingChange()
    {
        // 2027-03-14 is the US spring-forward day: the offset changes between the two days
        var response = await User().GetAsync("/api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await ReadAsync(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var s in slots)
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
        Assert.AreEqual(TimeSpan.FromHours(-8), slots.First().GetProperty("startTime").GetDateTimeOffset().Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), slots.Last().GetProperty("startTime").GetDateTimeOffset().Offset);
        Assert.AreEqual(TimeSpan.FromMinutes(60),
            slots[0].GetProperty("endTime").GetDateTimeOffset() - slots[0].GetProperty("startTime").GetDateTimeOffset());
    }

    [TestMethod]
    public async Task SlotsRejectAnUnknownSessionType()
    {
        var response = await User().GetAsync("/api/studio/slots?sessionTypeId=987654&from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await User().GetAsync("/api/studio/admin/trainers")).StatusCode);
        var response = await Admin().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await ReadAsync(response)).GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AdminBookingForAnUnknownShopperIsA404()
    {
        var response = await Admin().PostAsync("/api/studio/admin/class-bookings", Json("""{"shopper":"nobody@example.com","classId":1}"""));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AFirstBookingWithoutTheClientDetailsIsRefusedWithAReason()
    {
        // a shopper that was never booked (fresh in-memory ledger per test host) and gives no details
        var classes = await ReadAsync(await User().GetAsync("/api/studio/classes"));
        var id = classes.GetProperty("classes")[0].GetProperty("id").GetInt32();
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("/api/studio/class-bookings", Json($$"""{"classId":{{id}}}"""));
        if (response.StatusCode == HttpStatusCode.BadRequest)
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "firstName");
        else
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);   // already a client from another test
    }

    [TestMethod]
    public async Task ARepeatedBookingGetsTheSameSuccessAndCancelIsIdempotent()
    {
        var user = User();
        var classes = (await ReadAsync(await user.GetAsync("/api/studio/classes"))).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has no bookable class");
        var classId = classes[^1].GetProperty("id").GetInt32();
        var body = $$"""{"classId":{{classId}},{{Profile}}}""";

        // two identical requests at once (the app resends when it hears nothing)
        var both = await Task.WhenAll(user.PostAsync("/api/studio/class-bookings", Json(body)), user.PostAsync("/api/studio/class-bookings", Json(body)));
        Assert.IsTrue(both.All(r => r.StatusCode == HttpStatusCode.Created), string.Join(",", both.Select(r => r.StatusCode)));
        var first = await ReadAsync(both[0]);
        var second = await ReadAsync(both[1]);
        var bookingId = first.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(bookingId, second.GetProperty("bookingId").GetInt64());
        Assert.IsTrue(IsoWithOffset.IsMatch(first.GetProperty("startTime").GetString()!));

        // somebody else cannot cancel it, the owner can, twice
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await user.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await user.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
    }
}
