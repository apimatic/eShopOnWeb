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
/// Live tests against the Mindbody sandbox (no stubs). They are inconclusive, with a clear message, when the
/// Mindbody settings are not available (user-secrets or Mindbody__* environment variables).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private const int AppointmentSessionTypeId = 23;
    private static readonly object FirstBooking = new
    {
        homeLocationId = 1,
        addressLine1 = "1 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        birthDate = "1990-05-17",
        mobilePhone = "8055550100",
        referredBy = "Google",
    };

    private static HttpClient Client(string userName, params string[] roles)
    {
        var client = ProgramTest.NewClient;
        client.Timeout = TimeSpan.FromSeconds(90);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetToken(userName, roles));
        return client;
    }

    private static string NewShopper() => $"shopper-{Guid.NewGuid():N}@example.com";

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<JsonElement[]> UpcomingClasses(HttpClient client)
    {
        var response = await client.GetAsync("api/studio/classes");
        if (response.StatusCode == HttpStatusCode.BadGateway || response.StatusCode == HttpStatusCode.GatewayTimeout)
            Assert.Inconclusive("The Mindbody sandbox is not reachable or the Mindbody settings are missing: " + await response.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("classes").EnumerateArray().ToArray();
    }

    [TestMethod]
    public async Task StudioRoutesNeedAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = Client(NewShopper());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);

        var admin = Client("admin-" + Guid.NewGuid().ToString("N") + "@example.com", "Administrators");
        var response = await admin.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var trainers = (await Json(response)).GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _) && trainers[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task ClassTimesCarryAUtcOffset()
    {
        var classes = await UpcomingClasses(Client(NewShopper()));
        Assert.IsTrue(classes.Length > 0);
        foreach (var c in classes)
        {
            foreach (var field in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(field).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _) && (text.EndsWith("Z") || text[^6] is '+' or '-'), text);
            }
        }
    }

    [TestMethod]
    public async Task SlotsFollowDaylightSavingTime()
    {
        var client = Client(NewShopper());
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId={AppointmentSessionTypeId}&from=2027-03-13&to=2027-03-14");
        if (response.StatusCode == HttpStatusCode.BadGateway) Assert.Inconclusive("The Mindbody sandbox is not reachable.");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var starts = (await Json(response)).GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToArray();
        Assert.IsTrue(starts.Any(s => s.StartsWith("2027-03-13T06:00:00-08:00")), "before the change");
        Assert.IsTrue(starts.Any(s => s.StartsWith("2027-03-14T06:00:00-07:00")), "after the change");
    }

    [TestMethod]
    public async Task BookingAClassCreatesTheClientOnceAndRepeatsAnswerTheSame()
    {
        var shopper = NewShopper();
        var client = Client(shopper);
        var open = (await UpcomingClasses(client)).Where(c => c.GetProperty("spotsRemaining").GetInt32() > 1).ToArray();
        Assert.IsTrue(open.Length > 0, "the sandbox timetable has no class with a free place");
        var classId = open[^1].GetProperty("id").GetInt32();

        // the app resends when it gets no answer: three requests at the same moment must all succeed with one booking
        var body = new { classId, firstBooking = FirstBooking };
        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.PostAsJsonAsync("api/studio/class-bookings", body)));
        foreach (var r in responses) Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, await r.Content.ReadAsStringAsync());
        var ids = (await Task.WhenAll(responses.Select(Json))).Select(j => j.GetProperty("bookingId").GetInt64()).Distinct().ToArray();
        Assert.AreEqual(1, ids.Length);

        var cancelUrl = $"api/studio/class-bookings/{ids[0]}";
        Assert.AreEqual(HttpStatusCode.NotFound, (await Client(NewShopper()).DeleteAsync(cancelUrl)).StatusCode, "someone else's booking");
        for (var i = 0; i < 2; i++)
        {
            var cancel = await client.DeleteAsync(cancelUrl);
            Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        }
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheClientDetails()
    {
        var client = Client(NewShopper());
        var open = await UpcomingClasses(client);
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = open[0].GetProperty("id").GetInt32() });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsTrue((await Json(response)).GetProperty("reason").GetString()!.Contains("firstBooking"));
    }
}
