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
/// Runs against the real Mindbody sandbox (nothing is stubbed). The Mindbody settings come from the
/// <c>Mindbody:</c> configuration section (user-secrets or environment), never from a file in the repository.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static JsonElement Parse(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [TestMethod]
    public async Task StudioRoutesNeedASignedInUser()
    {
        var response = await Client(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        var body = Parse(await admin.Content.ReadAsStringAsync());
        var trainers = body.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        foreach (var name in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), $"trainer lacks {name}");
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = Parse(await response.Content.ReadAsStringAsync());
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), "startTime needs an offset");
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!), "endTime needs an offset");
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!) > DateTimeOffset.UtcNow.AddHours(-1), "a class that has started is listed");
        }
        var last = DateTimeOffset.Parse(classes.Last().GetProperty("startTime").GetString()!);
        Assert.IsTrue(last < DateTimeOffset.UtcNow.AddDays(9));
    }

    [TestMethod]
    public async Task SlotsNeedARangeAndListTimesWithOffsets()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=23")).StatusCode);

        var from = DateTime.UtcNow.Date.AddDays(2);
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId=23&from={from:yyyy-MM-dd}&to={from.AddDays(1):yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = Parse(await response.Content.ReadAsStringAsync()).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        Assert.IsTrue(slots.All(s => IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!) && IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!)));
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var client = Client(ApiTokenHelper.CreateUserToken($"studio-test-{Guid.NewGuid():N}@example.com"));
        var classId = await FirstClassId(client);
        var response = await client.PostAsync("api/studio/class-bookings", Json(new { classId }));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "streetAddress");
    }

    [TestMethod]
    public async Task ABookingSentTwiceAtOnceIsOneBookingAndCancelsOnce()
    {
        var user = $"studio-test-{Guid.NewGuid():N}@example.com";
        var client = Client(ApiTokenHelper.CreateUserToken(user));
        var classId = await FirstClassId(client);
        var body = new
        {
            classId,
            homeLocationId = 1,
            streetAddress = "870 Broad St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            dateOfBirth = "1990-05-17",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };

        var both = await Task.WhenAll(client.PostAsync("api/studio/class-bookings", Json(body)), client.PostAsync("api/studio/class-bookings", Json(body)));
        var texts = await Task.WhenAll(both.Select(r => r.Content.ReadAsStringAsync()));
        Assert.IsTrue(both.All(r => r.StatusCode == HttpStatusCode.Created), string.Join(" | ", texts));
        Assert.AreEqual(texts[0], texts[1], "both requests get the same success");
        var booking = Parse(texts[0]);
        Assert.IsTrue(IsoWithOffset.IsMatch(booking.GetProperty("startTime").GetString()!));
        var id = booking.GetProperty("bookingId").GetString();

        var other = Client(ApiTokenHelper.CreateUserToken($"studio-test-{Guid.NewGuid():N}@example.com"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode, "only the owner may cancel");

        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode, "a resent cancel is a success too");
    }

    private static async Task<int> FirstClassId(HttpClient client)
    {
        var body = Parse(await client.GetStringAsync("api/studio/classes"));
        return body.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2)
            .GetProperty("classId").GetInt32();
    }
}
