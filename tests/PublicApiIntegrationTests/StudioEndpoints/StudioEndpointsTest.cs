using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the Mindbody sandbox (credentials come from the Mindbody: configuration section, e.g. user-secrets).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private static HttpClient ClientFor(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ClientFor(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0, "the sandbox timetable has classes in the next 8 days");
        foreach (var c in classes.EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task RejectsReversedClassRange()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsSlotsAcrossDaylightSavingChange()
    {
        // 60 Min 1on1 is an appointment session type in the sandbox; the range spans the March DST change.
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-14");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        var first = slots[0].GetProperty("startTime").GetString()!;
        var last = slots[slots.GetArrayLength() - 1].GetProperty("startTime").GetString()!;
        Assert.IsTrue(IsoWithOffset.IsMatch(first));
        StringAssert.EndsWith(first, "-08:00");   // before the change
        StringAssert.EndsWith(last, "-07:00");    // after the change
    }

    [TestMethod]
    public async Task SlotsNeedASessionType()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministrators()
    {
        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        admin.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task FirstBookingWithoutProfileIsRefusedWithAReason()
    {
        // an unknown identity that is not a studio client must give its profile with the first booking
        var token = ApiTokenHelper.CreateTokenFor($"nobody-{Guid.NewGuid():N}@example.com");
        var body = new StringContent("{\"classId\":1}", Encoding.UTF8, "application/json");
        var response = await ClientFor(token).PostAsync("api/studio/class-bookings", body);
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, $"was {(int)response.StatusCode}");
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministrators()
    {
        var body = new StringContent("{\"shopper\":\"x@example.com\",\"classId\":1}", Encoding.UTF8, "application/json");
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/admin/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesBookingIsNotFound()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
