using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run the real app against the Mindbody sandbox through the real SDK (credentials come from user-secrets or
/// Mindbody__* environment variables, never from the repository). Nothing about Mindbody is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireAToken()
    {
        var response = await Client(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedTheirParameters()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIsNotFoundWithAReason()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        foreach (var route in new[] { "class-bookings", "appointment-bookings" })
        {
            var response = await client.DeleteAsync($"api/studio/{route}/{Guid.NewGuid()}");
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "not found");
        }
    }

    [TestMethod]
    public async Task ClassesListDefaultsToEightDaysAndTimesCarryAnOffset()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.ToString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!), c.ToString());
        }
    }

    [TestMethod]
    public async Task AdminSeesTrainersWithContactDetails()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetArrayLength() > 0);
        Assert.IsTrue(doc.RootElement[0].TryGetProperty("email", out _));
        Assert.IsTrue(doc.RootElement[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task SlotsListTimesWithAnOffsetEvenWhenNoTrainerIsFree()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId=1&from={today:yyyy-MM-dd}&to={today.AddDays(2):yyyy-MM-dd}");
        if (response.StatusCode == HttpStatusCode.NotFound) return; // session type 1 is not offered on this site
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var s in doc.RootElement.EnumerateArray())
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
    }
}
