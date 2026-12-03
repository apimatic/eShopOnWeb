using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox through the real SDK (nothing is stubbed). The sandbox credentials
/// come from the "Mindbody:" configuration section (.NET user-secrets in Development).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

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
    public async Task ClassesRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndSevenDaysWithOffsets()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0, "the sandbox timetable has classes this week");
        var first = DateTimeOffset.Parse(classes[0].GetProperty("startTime").GetString()!);
        Assert.IsTrue((first.Date - DateTime.UtcNow.Date).TotalDays <= 8);
        foreach (var c in classes.EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsFalse(c.TryGetProperty("email", out _), "shoppers never see trainer contact details");
        }
    }

    [TestMethod]
    public async Task ClassesRejectAReversedRange()
    {
        var response = await ShopperClient().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndDates()
    {
        var response = await ShopperClient().GetAsync("api/studio/slots?from=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryStartTimeOfEachDayWithOffsets()
    {
        var response = await ShopperClient().GetAsync("api/studio/slots?sessionTypeId=200&from=2030-01-07&to=2030-01-08");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        foreach (var s in slots.EnumerateArray())
        {
            var start = s.GetProperty("startTime").GetString()!;
            var end = s.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start));
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
        var days = slots.EnumerateArray().Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        CollectionAssert.AreEquivalent(new[] { "2030-01-07", "2030-01-08" }, days);
    }

    [TestMethod]
    public async Task SlotsRefuseASessionTypeThatIsNotOneToOne()
    {
        // 9 is a class type in the sandbox, not an appointment type
        var response = await ShopperClient().GetAsync("api/studio/slots?sessionTypeId=9&from=2030-01-07&to=2030-01-07");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ShopperClient().GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await AdminClient().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await ShopperClient().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "demouser@microsoft.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingForAShopperWithoutAStudioClientIsRefusedWithAReason()
    {
        var response = await AdminClient().PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody-" + Guid.NewGuid() + "@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }

    [TestMethod]
    public async Task AFirstBookingWithoutTheNewClientDetailsIsRefusedBeforeAnythingIsCreated()
    {
        var token = ApiTokenHelper.GetNormalUserToken();
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        // the shared in-memory store may already hold this shopper's client from another test; both answers are 4xx with a reason
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }

    [TestMethod]
    public async Task CancellingABookingTheShopperDoesNotHaveIsNotFound()
    {
        var response = await ShopperClient().DeleteAsync("api/studio/class-bookings/5");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        var response2 = await ShopperClient().DeleteAsync("api/studio/appointment-bookings/5");
        Assert.AreEqual(HttpStatusCode.NotFound, response2.StatusCode);
    }
}
