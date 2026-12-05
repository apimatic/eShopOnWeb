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
/// These run against the Mindbody sandbox (settings come from the Mindbody: configuration section, i.e. user-secrets).
/// </summary>
[TestClass]
public class StudioEndpointsTests
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task AnonymousCallersAreRefused()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);
        var post = await shopper.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task InvalidRangeIsA4xxWithAReason()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.GetAsync("/api/studio/classes?from=2030-02-01&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
    }

    [TestMethod]
    public async Task ClassesCarryStartAndEndWithAnOffset()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.GetAsync("/api/studio/classes");
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        var classes = JsonDocument.Parse(json).RootElement.GetProperty("classes");
        foreach (var c in classes.EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _) && (text.EndsWith("Z") || text[^6] is '+' or '-'), text);
            }
        }
    }

    [TestMethod]
    public async Task TrainersListForAdministrators()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.GetAsync("/api/studio/admin/trainers?pageSize=5");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(body.GetProperty("trainers").GetArrayLength() is > 0 and <= 5);
    }

    [TestMethod]
    public async Task BookingIsIdempotentAndCancelIsRepeatable()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var list = await (await shopper.GetAsync("/api/studio/classes")).Content.ReadFromJsonAsync<JsonElement>();
        var first = list.GetProperty("classes").EnumerateArray().Skip(3).FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object) Assert.Inconclusive("The sandbox has no bookable class right now.");
        var classId = first.GetProperty("id").GetInt32();

        var request = new
        {
            classId,
            client = new
            {
                firstName = "Demo", lastName = "Shopper", homeLocationId = 1, addressLine1 = "1 Main St", city = "San Luis Obispo",
                state = "CA", postalCode = "93401", birthDate = "1990-05-17", mobilePhone = "8055550123", referredBy = "Google",
            },
        };
        var one = await shopper.PostAsJsonAsync("/api/studio/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.OK, one.StatusCode, await one.Content.ReadAsStringAsync());
        var bookingId = (await one.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetInt64();

        // The app retries when it hears nothing: the same booking comes back, never a second one.
        var again = await shopper.PostAsJsonAsync("/api/studio/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(bookingId, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetInt64());

        // Somebody else's booking does not exist for the caller.
        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/class-bookings/{bookingId}")).StatusCode);
    }
}
