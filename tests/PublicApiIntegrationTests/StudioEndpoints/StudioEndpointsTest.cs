using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the real Mindbody sandbox through the API (the credentials come from the
/// <c>Mindbody:</c> user-secrets); nothing here stubs Mindbody.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static readonly System.Collections.Generic.Dictionary<string, object> FirstBookingDetails = new()
    {
        ["homeLocationId"] = 1,
        ["firstName"] = "Demo",
        ["lastName"] = "Shopper",
        ["streetAddress"] = "1 Main St",
        ["city"] = "Fresno",
        ["state"] = "CA",
        ["postalCode"] = "93650",
        ["dateOfBirth"] = "1990-05-17",
        ["mobilePhone"] = "5595550100",
        ["referredBy"] = "Google",
    };

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task StudioEndpointsNeedASignedInCaller()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.DeleteAsync("api/studio/class-bookings/x")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministrators()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        var post = await Shopper().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimesAndDefaultRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        var body = await Json(response);

        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        foreach (var c in body.GetProperty("classes").EnumerateArray())
        {
            var start = DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(end > start);
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$|Z$"));
        }
    }

    [TestMethod]
    public async Task RejectsBadDateRanges()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/classes?from=nope")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Shopper().GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01")).StatusCode);
    }

    [TestMethod]
    public async Task ListsSessionTimesForEveryDayOfALongRange()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=23&from=2027-01-01&to=2027-03-31");
        response.EnsureSuccessStatusCode();
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count();
        Assert.AreEqual(90, days);
        Assert.IsTrue(slots.All(s => DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)));
    }

    [TestMethod]
    public async Task ListsEveryTrainerAcrossPages()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        var body = await Json(response);
        Assert.IsTrue(body.GetProperty("count").GetInt32() > 100, "more than one page of staff must be returned");
    }

    [TestMethod]
    public async Task BookingAndCancellingAClassIsRepeatSafe()
    {
        var shopper = Shopper();
        var listing = await Json(await shopper.GetAsync($"api/studio/classes?from={DateTime.UtcNow.AddDays(10):yyyy-MM-dd}&to={DateTime.UtcNow.AddDays(14):yyyy-MM-dd}"));
        var classId = listing.GetProperty("classes").EnumerateArray().First().GetProperty("id").GetInt32();

        var details = new System.Collections.Generic.Dictionary<string, object>(FirstBookingDetails) { ["classId"] = classId };
        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", details);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var bookingId = (await Json(first)).GetProperty("bookingId").GetString()!;

        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetString());

        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        // an eShop user that is no studio client yet and gives no details
        var token = ApiTokenHelper.GetNormalUserToken();
        var response = await Client(token).PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest);
    }
}
