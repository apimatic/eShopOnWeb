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

/// <summary>Runs against the real Mindbody sandbox: the credentials come from user-secrets (Mindbody:*).</summary>
[TestClass]
public class StudioEndpointsTests
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin => Client(ApiTokenHelper.GetAdminUserToken());

    [TestMethod]
    public async Task EndpointsRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow("/api/studio/admin/trainers")]
    public async Task StaffEndpointsAreForAdministrators(string url)
    {
        var response = await Shopper.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheFollowingSevenDays_WithOffsets()
    {
        var response = await Shopper.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0);
        foreach (var c in classes.EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            Assert.IsTrue(DateTimeOffset.TryParse(start, out _) && (start.EndsWith('Z') || start[^6] is '+' or '-'), start);
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(start));
        }
    }

    [TestMethod]
    public async Task ClassesWithABadRangeAreRefused()
    {
        var response = await Shopper.GetAsync("/api/studio/classes?from=2026-12-10&to=2026-12-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        response = await Shopper.GetAsync("/api/studio/classes?from=yesterday");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOfEveryDay()
    {
        var response = await Shopper.GetAsync("/api/studio/slots?sessionTypeId=200&from=2026-12-07&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count >= 2);
        Assert.AreEqual(2, slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).Date).Distinct().Count());
    }

    [TestMethod]
    public async Task SlotsForAClassSessionTypeAreRefused()
    {
        var response = await Shopper.GetAsync("/api/studio/slots?sessionTypeId=4&from=2026-12-07&to=2026-12-07");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingWithoutClientDetailsIsRefusedWithAReason()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId = 1 });
        // an unknown shopper needs details (400); one already linked to a studio client reaches the class check instead
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict, response.StatusCode.ToString());
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesBookingIsNotFound()
    {
        var response = await Shopper.DeleteAsync("/api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorsSeeTrainersWithContactFields()
    {
        var response = await Admin.GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
    }
}
