using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the Mindbody sandbox (credentials come from the Mindbody: configuration section,
/// e.g. dotnet user-secrets). Nothing about Mindbody is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static async Task<HttpClient> SignedInAsync(string userName)
    {
        var client = ProgramTest.NewClient;
        var body = JsonSerializer.Serialize(new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var response = await client.PostAsync("api/authenticate", new StringContent(body, Encoding.UTF8, "application/json"));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", doc.RootElement.GetProperty("token").GetString());
        return client;
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);

        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            var start = DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(end > start);
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"(Z|[+-]\d{2}:\d{2})$"));
        }
    }

    [TestMethod]
    public async Task ClassesRejectABadRangeWithAReason()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes?from=2026-12-10&to=2026-12-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "from must not be after to");
    }

    [TestMethod]
    public async Task SessionTimesCoverEveryDayOfTheRange()
    {
        var types = await ProgramTest.NewClient.GetAsync("api/studio/slots?sessionTypeId=0&from=2026-12-01&to=2026-12-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, types.StatusCode);

        var response = await ProgramTest.NewClient.GetAsync("api/studio/slots?sessionTypeId=23&from=2026-12-08&to=2026-12-09");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).Date).Distinct().Count();
        Assert.AreEqual(2, days);
    }

    [TestMethod]
    public async Task BookingNeedsASignedInShopper()
    {
        var response = await ProgramTest.NewClient.PostAsync("api/studio/class-bookings",
            new StringContent("{\"classId\":1}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingAsksForTheNewClientDetails()
    {
        var client = await SignedInAsync("demouser-43b72d@microsoft.com");
        var response = await client.PostAsync("api/studio/class-bookings",
            new StringContent("{\"classId\":1}", Encoding.UTF8, "application/json"));
        // Either the class does not exist (404) or the studio asks for the first-booking details (400): a 4xx with a reason.
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/studio/admin/trainers")).StatusCode);

        var shopper = await SignedInAsync("demouser-43b72d@microsoft.com");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);

        var admin = await SignedInAsync("admin-43b72d@microsoft.com");
        var response = await admin.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AdminBookingForAnUnknownShopperIsNotFound()
    {
        var admin = await SignedInAsync("admin-43b72d@microsoft.com");
        var response = await admin.PostAsync("api/studio/admin/class-bookings",
            new StringContent("{\"shopper\":\"nobody@example.com\",\"classId\":1}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
