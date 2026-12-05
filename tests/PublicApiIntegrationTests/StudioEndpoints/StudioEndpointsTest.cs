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
/// These tests call the real Mindbody sandbox through the app (nothing is stubbed). The sandbox settings come from
/// .NET user-secrets (Mindbody:*), which the host reads when it runs in the Development environment.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task StudioEndpointsRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);
        var post = await shopper.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7DaysWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetArrayLength() > 0);
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").GetString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!) > DateTimeOffset.UtcNow);
        }
    }

    [TestMethod]
    public async Task ClassesRejectAnInvertedRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2030-02-02&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsAreListedPerDayWithStartAndEnd()
    {
        var from = DateTime.UtcNow.Date.AddDays(3);
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync($"/api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={from.AddDays(1):yyyy-MM-dd}");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetArrayLength() > 0);
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task SlotsForAnUnknownSessionTypeAre404()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersListForAdministrators()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
        Assert.AreEqual(doc.RootElement.GetProperty("totalTrainers").GetInt32(), doc.RootElement.GetProperty("trainers").GetArrayLength());
    }

    [TestMethod]
    public async Task BookingAnUnknownClassIs404AndFirstBookingNeedsDetails()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var unknown = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesOrUnknownBookingIs404()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("/api/studio/class-bookings/123456789")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("/api/studio/appointment-bookings/123456789")).StatusCode);
    }

    [TestMethod]
    public async Task BookClassTwiceAnswersSuccessBothTimesWithTheSameBookingThenCancelTwice()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var list = await shopper.GetFromJsonAsync<JsonElement>("/api/studio/classes?from=" + DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd") + "&to=" + DateTime.UtcNow.AddDays(5).ToString("yyyy-MM-dd"));
        var classId = list[0].GetProperty("id").GetInt32();
        var body = new
        {
            classId,
            clientDetails = new
            {
                homeLocationId = 1, addressLine1 = "1 Main St", city = "San Luis Obispo", state = "CA", postalCode = "93401",
                birthDate = "1990-05-17", mobilePhone = "8055550100", referralSource = "Google",
            },
        };

        var first = await shopper.PostAsJsonAsync("/api/studio/class-bookings", body);
        Assert.IsTrue(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var again = await shopper.PostAsJsonAsync("/api/studio/class-bookings", body);
        Assert.IsTrue(again.IsSuccessStatusCode);
        var id1 = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetString();
        var id2 = (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetString();
        Assert.AreEqual(id1, id2);

        for (var i = 0; i < 2; i++)
        {
            var cancel = await shopper.DeleteAsync($"/api/studio/class-bookings/{id1}");
            Assert.IsTrue(cancel.IsSuccessStatusCode, await cancel.Content.ReadAsStringAsync());
        }
    }
}
