using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the real Mindbody sandbox (credentials come from user-secrets); nothing is stubbed.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static void AssertIsoWithOffset(string value)
    {
        // an ISO-8601 date-time that ends in a UTC offset (or Z)
        Assert.IsTrue(DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out _), value);
    }

    [TestMethod]
    public async Task ClassesNeedAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsAttendableClassesWithOffsetTimes()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("items");
        Assert.IsTrue(items.GetArrayLength() > 0);
        foreach (var item in items.EnumerateArray())
        {
            AssertIsoWithOffset(item.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(item.GetProperty("endTime").GetString()!);
        }
    }

    [TestMethod]
    public async Task ClassesRefuseABackwardsRangeWithAReason()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task ListsSessionTimesForEachDay()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2030-06-03&to=2030-06-04");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("items");
        Assert.IsTrue(items.GetArrayLength() > 0);
        var first = items[0];
        AssertIsoWithOffset(first.GetProperty("startTime").GetString()!);
        Assert.AreEqual(TimeSpan.FromMinutes(60),
            DateTimeOffset.Parse(first.GetProperty("endTime").GetString()!, CultureInfo.InvariantCulture) -
            DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!, CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task UnknownSessionTypeIsNotFound()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-06-03&to=2030-06-04");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var asShopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, asShopper.StatusCode);

        var asAdmin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        asAdmin.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await asAdmin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("items").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task FirstBookingWithoutNewClientDetailsIsRefusedWithAReason()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, response.StatusCode.ToString());
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesOrUnknownBookingIsNotFound()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var cls = await client.DeleteAsync("api/studio/class-bookings/not-a-booking");
        var appt = await client.DeleteAsync("api/studio/appointment-bookings/not-a-booking");
        Assert.AreEqual(HttpStatusCode.NotFound, cls.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, appt.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingForAShopperWithoutAStudioAccountIsRefused()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody-studio@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsNotForShoppers()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
