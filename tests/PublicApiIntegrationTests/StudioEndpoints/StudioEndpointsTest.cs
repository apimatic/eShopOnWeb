using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox (credentials come from the MINDBODY_* environment variables); nothing is stubbed.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d[+-]\d\d:\d\d$");

    private static readonly object Details = new
    {
        homeLocationId = 1,
        addressLine1 = "4051 S Broad St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-04-12",
        mobilePhone = "8055551234",
        referredBy = "Google",
    };

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task StudioRoutesNeedAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "x", classId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayPlusSevenDaysWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        response.EnsureSuccessStatusCode();
        var body = await Json(response);
        var from = DateTime.Parse(body.GetProperty("from").GetString()!);
        var to = DateTime.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, (to - from).Days);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            var trainer = c.GetProperty("trainer");
            Assert.IsFalse(trainer.ValueKind == JsonValueKind.Object && trainer.TryGetProperty("email", out _),
                "a shopper never sees trainer contact details");
        }
    }

    [TestMethod]
    public async Task ClassRangeMustBeOrdered()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeWithOffsetsWhetherOrNotATrainerIsFree()
    {
        var day = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync($"/api/studio/slots?sessionTypeId=265&from={day}&to={day}");
        response.EnsureSuccessStatusCode();
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        Assert.IsTrue(slots.All(s => IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!) && IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!)));
    }

    [TestMethod]
    public async Task SlotsRefuseAClassSessionType()
    {
        var day = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync($"/api/studio/slots?sessionTypeId=9&from={day}&to={day}");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorsSeeTrainersWithContactDetails()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        var trainers = (await Json(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.All(t => t.TryGetProperty("email", out _) && t.TryGetProperty("mobilePhone", out _) && t.TryGetProperty("address", out _)));
    }

    [TestMethod]
    public async Task UnknownClassIsNotFoundAndUnreadableBodyIsBadRequest()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId = 999999999, details = Details })).StatusCode);
        var bad = await shopper.PostAsync("/api/studio/class-bookings", new StringContent("{bad", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [TestMethod]
    public async Task ARepeatedBookingAnswersTheSameBookingAndCancelIsIdempotent()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var day = DateTime.UtcNow.AddDays(4).ToString("yyyy-MM-dd");
        var classes = await Json(await shopper.GetAsync($"/api/studio/classes?from={day}&to={day}"));
        var classId = classes.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("spotsLeft").GetInt32() > 3).GetProperty("classId").GetInt32();

        var first = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId, details = Details });
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var bookingId = (await Json(first)).GetProperty("bookingId").GetInt64();

        var repeat = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(bookingId, (await Json(repeat)).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.NotFound, (await Client(ApiTokenHelper.GetAdminUserToken()).DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode,
            "another shopper's booking is not found");
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
    }
}
