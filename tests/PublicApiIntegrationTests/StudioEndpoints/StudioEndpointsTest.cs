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

/// <summary>
/// These run against the real Mindbody sandbox (credentials come from the Mindbody: configuration section,
/// i.e. user-secrets or Mindbody__* environment variables); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$");

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task ClassesListRequiresSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesCarryStartAndEndWithUtcOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next week");
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").ToString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!), c.GetProperty("endTime").ToString());
            Assert.IsFalse(c.TryGetProperty("email", out _));
        }
    }

    [TestMethod]
    public async Task ClassesRejectAReversedRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-02-10&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayWithOffsets()
    {
        var from = DateTime.UtcNow.Date.AddDays(2);
        var url = $"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={from.AddDays(1):yyyy-MM-dd}";
        var response = await Shopper().GetAsync(url);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        Assert.AreEqual(2, slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count());
        Assert.IsTrue(slots.All(s => IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!)
                                     && IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!)));
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.All(t => t.TryGetProperty("email", out _) && t.TryGetProperty("mobilePhone", out _)));
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await Shopper().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ABookingIsOneBookingHoweverOftenItIsSentAndCancelsOnlyForItsOwner()
    {
        var classes = (await Json(await Shopper().GetAsync("api/studio/classes")))
            .GetProperty("classes").EnumerateArray()
            .Where(c => !c.GetProperty("isFull").GetBoolean() && c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number
                        && c.GetProperty("spotsLeft").GetInt32() > 2)
            .ToList();
        Assert.IsTrue(classes.Count > 0, "needs a class with room");
        var classId = classes[^1].GetProperty("id").GetInt32();

        var details = new
        {
            classId,
            homeLocationId = 1,
            addressLine1 = "4051 S Broad St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-04-23",
            mobilePhone = "8055550123",
            howHeard = "Google",
        };

        var shopper = Shopper();
        var both = await Task.WhenAll(
            shopper.PostAsJsonAsync("api/studio/class-bookings", details),
            shopper.PostAsJsonAsync("api/studio/class-bookings", details));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var id = (await Json(both[0])).GetProperty("bookingId").GetString();
        Assert.AreEqual(id, (await Json(both[1])).GetProperty("bookingId").GetString());

        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(id, (await Json(again)).GetProperty("bookingId").GetString());

        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }
}
