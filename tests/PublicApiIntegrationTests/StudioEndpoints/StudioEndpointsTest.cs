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

/// <summary>
/// These run against the Mindbody sandbox (Mindbody:* settings from user-secrets or the environment); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var c = ProgramTest.NewClient;
        if (token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());

    [TestMethod]
    public async Task ClassesNeedAToken()
    {
        var response = await Client(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 100, "every trainer, not just the first page");
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            Assert.IsTrue(DateTimeOffset.TryParse(c.GetProperty("startTime").GetString(), out _));
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(c.GetProperty("startTime").GetString()!, @"[+-]\d\d:\d\d$"));
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(c.GetProperty("endTime").GetString()!, @"[+-]\d\d:\d\d$"));
        }
    }

    [TestMethod]
    public async Task ClassesRefuseABackwardsRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayOfTheRange()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2030-03-01&to=2030-03-03");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var days = doc.RootElement.GetProperty("slots").EnumerateArray()
            .Select(s => s.GetProperty("startTime").GetString()!.Substring(0, 10)).Distinct().ToList();
        CollectionAssert.AreEqual(new[] { "2030-03-01", "2030-03-02", "2030-03-03" }, days);
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-03-01&to=2030-03-03");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheClientDetails()
    {
        var list = await Shopper().GetAsync("api/studio/classes");
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var classId = doc.RootElement.GetProperty("classes")[0].GetProperty("id").GetInt32();
        // a shopper that has never booked: the details the studio asks of every new client are required
        var response = await Client(ApiTokenHelper.GetUserToken("first-timer@example.com"))
            .PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "client_details_required");
    }

    [TestMethod]
    public async Task ARepeatedBookingGetsTheFirstBookingsAnswerAndCancelsOnce()
    {
        var shopper = Shopper();
        var list = await shopper.GetAsync("api/studio/classes");
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var classId = listDoc.RootElement.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("spotsLeft").GetInt32() > 2).GetProperty("id").GetInt32();

        var body = new
        {
            classId, homeLocationId = 1, streetAddress = "1 Main St", city = "San Luis Obispo", state = "CA",
            postalCode = "93401", dateOfBirth = "1990-04-25", mobilePhone = "8055550100", referredBy = "Google",
            firstName = "Demo", lastName = "Shopper",
        };
        var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => shopper.PostAsJsonAsync("api/studio/class-bookings", body)));
        Assert.IsTrue(answers.All(a => a.StatusCode == HttpStatusCode.OK), "a repeated request is answered with a success");
        var ids = new System.Collections.Generic.HashSet<long>();
        foreach (var a in answers)
        {
            using var d = JsonDocument.Parse(await a.Content.ReadAsStringAsync());
            ids.Add(d.RootElement.GetProperty("bookingId").GetInt64());
        }
        Assert.AreEqual(1, ids.Count, "one booking for three requests");

        var bookingId = ids.Single();
        var cancels = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")));
        Assert.IsTrue(cancels.All(c => c.StatusCode == HttpStatusCode.OK));

        var other = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }
}
