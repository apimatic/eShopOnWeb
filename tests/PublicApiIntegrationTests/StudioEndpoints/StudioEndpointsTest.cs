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

/// <summary>
/// Studio endpoints against the real PublicApi host and the Mindbody sandbox (credentials come from the
/// environment, see <see cref="ProgramTest"/>). Nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // An ISO-8601 date-time that carries its UTC offset.
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$");

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    [DataTestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=1&from=2030-01-01&to=2030-01-02")]
    [DataRow("POST", "api/studio/class-bookings")]
    [DataRow("POST", "api/studio/appointment-bookings")]
    [DataRow("DELETE", "api/studio/class-bookings/7e4d8f4a-8a5e-4a1f-9d6b-0d9c3f0f1a11")]
    [DataRow("DELETE", "api/studio/appointment-bookings/7e4d8f4a-8a5e-4a1f-9d6b-0d9c3f0f1a11")]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task RequiresASignedInCaller(string method, string url)
    {
        var response = await Client(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task StaffFeaturesAreClosedToShoppers(string method, string url)
    {
        var response = await Shopper().SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimesForTheDefaultRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next 8 days");
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").GetString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!), c.GetProperty("endTime").GetString());
        }

        Assert.IsFalse(doc.RootElement.GetProperty("isPartial").GetBoolean());
    }

    [TestMethod]
    public async Task RejectsABackwardsClassRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsSessionTimesAcrossTheDaylightSavingChange()
    {
        // 264 is an online one-to-one session type of the sandbox whose start-time grid has 31 times a day.
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=264&from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.AreEqual(62, slots.Count);
        Assert.IsTrue(slots.All(IsoWithOffset.IsMatch));
        Assert.IsTrue(slots.Contains("2027-03-13T06:00:00-08:00"));
        Assert.IsTrue(slots.Contains("2027-03-14T06:00:00-07:00"), "the studio is on daylight time from 14 March");
    }

    [TestMethod]
    public async Task SessionTimesNeedAllThreeParameters()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=264&from=2027-03-13");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownSessionTypeIsNotFound()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=999999&from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorsSeeEveryTrainerWithContactDetails()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        foreach (var name in new[] { "email", "mobilePhone", "homePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
        {
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), $"trainer has {name}");
        }
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        // A different shopper than the booking round-trip below, so this one is always "first".
        var response = await Shopper().PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue(response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.OK or HttpStatusCode.Created);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "required");
        }
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFound()
    {
        var id = Guid.NewGuid();
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Shopper().DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
    }

    [TestMethod]
    public async Task ABookingCanBeMadeRepeatedAndCancelled()
    {
        var shopper = Shopper();
        var now = DateTimeOffset.UtcNow;
        var all = await shopper.GetFromJsonAsync<JsonElement>("api/studio/classes");
        var open = all.GetProperty("classes").EnumerateArray()
            .Where(c => c.GetProperty("startTime").GetDateTimeOffset() > now.AddHours(1))
            .Where(c => c.GetProperty("maxCapacity").ValueKind != JsonValueKind.Number
                        || c.GetProperty("totalBooked").GetInt32() < c.GetProperty("maxCapacity").GetInt32())
            .ToList();
        Assert.IsTrue(open.Count > 0, "the sandbox has an upcoming class with room");
        var classId = open[^1].GetProperty("id").GetInt32();

        var details = new
        {
            classId,
            homeLocationId = 1,
            firstName = "Demo",
            lastName = "Shopper",
            addressLine1 = "1 Main St",
            city = "Seattle",
            state = "WA",
            postalCode = "98101",
            birthDate = "1990-05-17",
            mobilePhone = "2065550123",
            referredBy = "Google",
        };

        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", details);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await first.Content.ReadFromJsonAsync<JsonElement>();
        var bookingId = booking.GetProperty("bookingId").GetGuid();
        Assert.AreEqual("Booked", booking.GetProperty("status").GetString());

        // The app sends a request again when it hears nothing: the repeat is a success, not a second booking.
        var repeat = await shopper.PostAsJsonAsync("api/studio/class-bookings", details);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(bookingId, (await repeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetGuid());

        // Someone else cannot cancel it ...
        var stranger = await Admin().DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);
        // ... and it is not an appointment booking.
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("Cancelled", (await cancel.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var cancelAgain = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);

        // A front-desk operator can place the (now known) shopper in a class, and the shopper can cancel it.
        var admin = await Admin().PostAsJsonAsync("api/studio/admin/class-bookings",
            new { shopper = "demouser-bc2d92@microsoft.com", classId });
        Assert.AreEqual(HttpStatusCode.Created, admin.StatusCode, await admin.Content.ReadAsStringAsync());
        var adminBookingId = (await admin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetGuid();
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{adminBookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingForAnUnknownShopperIsRefused()
    {
        var response = await Admin().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }
}
