using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the real Mindbody sandbox (credentials come from the Mindbody: configuration section,
/// e.g. dotnet user-secrets). Nothing about Mindbody is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ShopperClient()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient AdminClient()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimesForTheDefaultRange()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox site has classes in the next 7 days");
        foreach (var c in classes)
        {
            var start = DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!);
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$"));
            Assert.IsTrue(end > start);
            Assert.IsTrue(start > DateTimeOffset.UtcNow, "only classes that can still be attended");
            Assert.IsTrue(start < DateTimeOffset.UtcNow.AddDays(9));
        }
    }

    [TestMethod]
    public async Task RejectsAnInvertedClassRange()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsSessionTimesForAnySessionTypeRange()
    {
        var date = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await ShopperClient().GetAsync($"api/studio/slots?sessionTypeId=23&from={date}&to={date}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var first = slots[0];
        Assert.AreEqual(TimeSpan.FromMinutes(30),
            DateTimeOffset.Parse(first.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!));
    }

    [TestMethod]
    public async Task SlotsNeedTheSessionTypeAndBothDates()
    {
        var response = await ShopperClient().GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownSessionTypeIsNotFound()
    {
        var response = await ShopperClient().GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ShopperClient().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await AdminClient().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await ShopperClient().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        // The shopper has no studio client yet, so a booking without the details is refused with the missing fields named.
        var classes = await ShopperClient().GetAsync("api/studio/classes");
        using var doc = JsonDocument.Parse(await classes.Content.ReadAsStringAsync());
        var classId = doc.RootElement.GetProperty("classes")[0].GetProperty("classId").GetInt32();

        var response = await ShopperClient().PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "birthDate");
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFound()
    {
        var response = await ShopperClient().DeleteAsync("api/studio/class-bookings/1");
        Assert.IsTrue(response.StatusCode is HttpStatusCode.NotFound);
    }
}
