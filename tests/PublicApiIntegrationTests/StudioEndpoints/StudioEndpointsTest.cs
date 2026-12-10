using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox through the app: the Mindbody:* settings come from user-secrets
/// and nothing is stubbed. Bookings they make are cancelled again.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Shopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient Operator()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task StudioEndpointsRequireSignIn()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/slots?sessionTypeId=23&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);
        var body = JsonContent.Create(new { userName = "someone@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("/api/studio/admin/class-bookings", body)).StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var response = await Shopper().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var classes = (await Json(response)).GetProperty("classes").EnumerateArray().ToList();
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            StringAssert.Matches(start, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$"));
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow.AddMinutes(-1), "past classes are not offered");
        }
    }

    [TestMethod]
    public async Task RejectsAnInvertedRange()
    {
        var response = await Shopper().GetAsync("/api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task ListsSessionTimesForEveryDayInTheRange()
    {
        var response = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=23&from=2030-06-03&to=2030-06-05");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).Date).Distinct().ToList();
        Assert.AreEqual(3, days.Count);
        Assert.IsTrue(slots.All(s => s.GetProperty("startTime").GetString()!.EndsWith("-07:00")), "June is daylight time at the sandbox studio");
    }

    [TestMethod]
    public async Task RejectsASessionTypeThatIsNotOneToOne()
    {
        // 4 is a class-type session type of the sandbox site
        var response = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=4&from=2030-06-03&to=2030-06-05");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        // Use an identity that has no studio client yet.
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            ApiTokenHelper.CreateTokenFor($"newshopper-{Guid.NewGuid():N}@example.com"));
        var response = await client.PostAsync("/api/studio/class-bookings", JsonContent.Create(new { classId = 1 }));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "streetAddress");
    }

    [TestMethod]
    public async Task OperatorSeesTrainersWithContactDetails()
    {
        var response = await Operator().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Json(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String ||
                                        t.GetProperty("homePhone").ValueKind == JsonValueKind.String));
    }

    [TestMethod]
    public async Task BooksAndCancelsAClassAndRepeatsAreHarmless()
    {
        var shopper = ProgramTest.NewClient;
        var user = $"studiotest-{Guid.NewGuid():N}@example.com";
        shopper.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateTokenFor(user));

        var list = await Json(await shopper.GetAsync($"/api/studio/classes?from={DateTime.UtcNow.AddDays(1):yyyy-MM-dd}&to={DateTime.UtcNow.AddDays(5):yyyy-MM-dd}"));
        var classId = list.GetProperty("classes").EnumerateArray().First().GetProperty("id").GetInt32();

        var request = new
        {
            classId,
            homeLocationId = 1,
            streetAddress = "1 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-05-17",
            mobilePhone = "8055551234",
            referredBy = "Google",
        };

        // The app retries when it gets no answer: concurrent identical requests give one booking.
        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => shopper.PostAsJsonAsync("/api/studio/class-bookings", request)));
        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), string.Join(" | ", responses.Select(r => r.StatusCode)));
        var ids = (await Task.WhenAll(responses.Select(Json))).Select(j => j.GetProperty("bookingId").GetInt64()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);

        // A shopper cannot cancel someone else's booking
        var other = Shopper();
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/studio/class-bookings/{ids[0]}")).StatusCode);

        var cancel = await shopper.DeleteAsync($"/api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
        // and a repeated cancel is still a success
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/class-bookings/{ids[0]}")).StatusCode);
    }
}
