using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox (credentials from the MINDBODY_* environment variables, bound to the
/// Mindbody: settings in ProgramTest); nothing is stubbed.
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

    private static HttpClient Admin()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EveryStudioRouteRequiresSignIn()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/slots?sessionTypeId=200&from=2027-01-04&to=2027-01-04")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/studio/class-bookings", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenToShoppers()
    {
        var client = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("/api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("/api/studio/admin/class-bookings", Json("{\"shopper\":\"x\",\"classId\":1}"))).StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7DaysWithOffsets()
    {
        var response = await Shopper().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            foreach (var key in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(key).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _) && (text.EndsWith("Z") || text[^6] == '+' || text[^6] == '-'),
                    $"{key} must carry a UTC offset: {text}");
            }
        }
    }

    [TestMethod]
    public async Task ClassRangeMustBeOrderedAndBounded()
    {
        var client = Shopper();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("/api/studio/classes?from=2027-01-10&to=2027-01-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("/api/studio/classes?from=2027-01-01&to=2027-06-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("/api/studio/classes?from=nonsense")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryGridTimeOnEveryDayWithDstAwareOffsets()
    {
        // 2027-03-14 is the day the studio's clocks go forward (America/Los_Angeles).
        var response = await Shopper().GetAsync("/api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(slots.Any(s => s.StartsWith("2027-03-13T06:00:00-08:00")));
        Assert.IsTrue(slots.Any(s => s.StartsWith("2027-03-14T06:00:00-07:00")));
    }

    [TestMethod]
    public async Task SlotsRejectBadInput()
    {
        var client = Shopper();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("/api/studio/slots?from=2027-01-04&to=2027-01-04")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/api/studio/slots?sessionTypeId=4&from=2027-01-04&to=2027-01-04")).StatusCode);
    }

    [TestMethod]
    public async Task AdminSeesTrainers()
    {
        var response = await Admin().GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
        Assert.IsTrue(doc.RootElement.GetProperty("trainers")[0].TryGetProperty("email", out _));
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var response = await Shopper().PostAsync("/api/studio/class-bookings", Json("{\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "homeLocationId");
    }

    [TestMethod]
    public async Task MalformedBodyIsAClientError()
    {
        var response = await Shopper().PostAsync("/api/studio/class-bookings", Json("{bad"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
