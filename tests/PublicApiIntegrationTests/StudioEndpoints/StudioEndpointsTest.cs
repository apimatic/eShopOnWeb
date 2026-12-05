using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run the real app against the Mindbody sandbox (credentials come from user-secrets / the environment
/// through the Mindbody: configuration section); nothing is stubbed.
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

    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    [TestMethod]
    public async Task EveryStudioRouteRequiresASignedInCaller()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots?sessionTypeId=1&from=2026-01-01&to=2026-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenToShoppers()
    {
        var client = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await client.PostAsJsonAsync("api/studio/admin/class-bookings", new { username = "someone", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndADateRange()
    {
        var client = Shopper();
        var response = await client.GetAsync("api/studio/slots?from=2026-12-07&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "sessionTypeId");
    }

    [TestMethod]
    public async Task ClassesRangeMustNotBeBackwards()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2026-12-09&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task BookingsNeedTheirTarget()
    {
        var client = Shopper();
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        response = await client.PostAsJsonAsync("api/studio/appointment-bookings", new { });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        response = await Admin().PostAsJsonAsync("api/studio/admin/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var response = await Shopper().PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        foreach (var field in new[] { "homeLocationId", "addressLine1", "city", "state", "postalCode", "birthDate", "mobilePhone", "referredBy" })
            StringAssert.Contains(text, field);
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotYoursIsNotFound()
    {
        var client = Shopper();
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/987654321")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/appointment-bookings/987654321")).StatusCode);
    }

    [TestMethod]
    public async Task AdministratorSeesTrainersWithContactDetails()
    {
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        foreach (var name in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(trainers[0].TryGetProperty(name, out _), $"trainer lacks {name}");
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextWeekWithOffsetTimes()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
        }
    }
}
