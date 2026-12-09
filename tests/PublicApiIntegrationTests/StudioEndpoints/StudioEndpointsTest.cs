using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox (credentials come from user-secrets / the Mindbody__ environment variables).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => ClientFor(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => ClientFor(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var response = await Shopper.GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            // ISO-8601 date-time with a UTC offset
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"T\d\d:\d\d:\d\d[+-]\d\d:\d\d$"));
            StringAssert.Matches(c.GetProperty("endTime").GetString()!, new System.Text.RegularExpressions.Regex(@"T\d\d:\d\d:\d\d[+-]\d\d:\d\d$"));
        }
    }

    [TestMethod]
    public async Task RejectsBackwardsClassRange()
    {
        var response = await Shopper.GetAsync("api/studio/classes?from=2030-02-10&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsSessionTimesForEachDay()
    {
        var response = await Shopper.GetAsync("api/studio/slots?sessionTypeId=200&from=2030-03-01&to=2030-03-02");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        Assert.IsTrue(slots[0].GetProperty("startTime").GetString()!.StartsWith("2030-03-01T"));
        Assert.IsTrue(slots[slots.GetArrayLength() - 1].GetProperty("startTime").GetString()!.StartsWith("2030-03-02T"));
    }

    [TestMethod]
    public async Task SessionTimesRefuseAClassSessionType()
    {
        var response = await Shopper.GetAsync("api/studio/slots?sessionTypeId=4&from=2030-03-01&to=2030-03-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper.GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await Admin.GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AdminBookingForUnknownShopperIsRefusedWithAReason()
    {
        var response = await Admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody-at-all@example.com", classId = 1 });
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFound()
    {
        var response = await Shopper.DeleteAsync("api/studio/appointment-bookings/1");
        Assert.IsTrue(response.StatusCode is HttpStatusCode.NotFound);
    }
}
