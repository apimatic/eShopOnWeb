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
/// These talk to the Mindbody sandbox through the real SDK (credentials come from the Mindbody: configuration
/// section, i.e. user-secrets); nothing is stubbed.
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

    private static HttpClient Shopper() => ClientFor(ApiTokenHelper.GetNormalUserToken());

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsetTimes()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            var start = DateTimeOffset.ParseExact(c.GetProperty("startTime").GetString()!, "yyyy-MM-dd'T'HH:mm:sszzz", null);
            var end = DateTimeOffset.ParseExact(c.GetProperty("endTime").GetString()!, "yyyy-MM-dd'T'HH:mm:sszzz", null);
            Assert.IsTrue(end > start);
            Assert.IsTrue(start > DateTimeOffset.UtcNow.AddMinutes(-1), "only classes that can still be attended are listed");
            Assert.IsTrue(start < DateTimeOffset.UtcNow.AddDays(9));
        }
    }

    [TestMethod]
    public async Task ClassesRejectAReversedRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOnEachDayWithOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2030-03-04&to=2030-03-05");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0 && slots.Count % 2 == 0, "the same grid on both days");
        var first = DateTimeOffset.ParseExact(slots[0].GetProperty("startTime").GetString()!, "yyyy-MM-dd'T'HH:mm:sszzz", null);
        var firstEnd = DateTimeOffset.ParseExact(slots[0].GetProperty("endTime").GetString()!, "yyyy-MM-dd'T'HH:mm:sszzz", null);
        Assert.AreEqual(TimeSpan.FromMinutes(60), firstEnd - first);
    }

    [TestMethod]
    public async Task SlotsRefuseASessionTypeThatIsNotAOneToOneSession()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=4&from=2030-03-04&to=2030-03-05");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsAndCarryContactDetails()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
    }

    [TestMethod]
    public async Task FirstBookingWithoutRegistrationIsRefusedWithAReason()
    {
        var shopper = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "registration");
    }

    [TestMethod]
    public async Task BookingEndpointsRequireASignedInCaller()
    {
        var response = await ProgramTest.NewClient.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AShopperCannotCancelABookingThatIsNotTheirs()
    {
        var response = await Shopper().DeleteAsync("api/studio/class-bookings/999999999");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await Shopper().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
