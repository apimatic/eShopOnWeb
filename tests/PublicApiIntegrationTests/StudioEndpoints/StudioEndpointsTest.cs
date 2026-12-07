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
/// The studio endpoints against the Mindbody sandbox. The sandbox credentials come from the "Mindbody:"
/// configuration section (user-secrets or environment variables), never from this repository.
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

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task ClassesRequireASignedInUser()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDaysWithOffsets()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var body = await ReadAsync(response);
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        foreach (var item in body.GetProperty("items").EnumerateArray())
        {
            // every time carries its UTC offset
            var start = item.GetProperty("startTime").GetString()!;
            var end = item.GetProperty("endTime").GetString()!;
            var s = DateTimeOffset.Parse(start);
            var e = DateTimeOffset.Parse(end);
            StringAssert.Matches(start, new System.Text.RegularExpressions.Regex(@"(Z|[+-]\d\d:\d\d)$"));
            Assert.IsTrue(e > s);
            Assert.IsTrue(s > DateTimeOffset.UtcNow.AddMinutes(-1), "classes already started are not listed");
            Assert.IsTrue(s < DateTimeOffset.UtcNow.AddDays(9));
        }
    }

    [TestMethod]
    public async Task ClassesRejectAnInvertedRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-02-10&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsAreListedForEveryDayWhetherOrNotATrainerIsFree()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var from = DateTime.UtcNow.Date.AddDays(14);
        var to = from.AddDays(2);
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId=23&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var items = (await ReadAsync(response)).GetProperty("items").EnumerateArray().ToList();
        Assert.IsTrue(items.Count > 0);
        var days = items.Select(i => DateTimeOffset.Parse(i.GetProperty("startTime").GetString()!).Date).Distinct().Count();
        Assert.AreEqual(3, days);
        foreach (var item in items)
            Assert.IsTrue(DateTimeOffset.Parse(item.GetProperty("endTime").GetString()!) >
                          DateTimeOffset.Parse(item.GetProperty("startTime").GetString()!));
    }

    [TestMethod]
    public async Task SlotsRejectAnUnknownSessionType()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-02-01&to=2030-02-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        var items = (await ReadAsync(admin)).GetProperty("items");
        Assert.IsTrue(items.GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task AFirstBookingWithoutTheClientDetailsIsRefusedWithAReason()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var classes = await ReadAsync(await client.GetAsync("api/studio/classes?from=" +
            DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd") + "&to=" + DateTime.UtcNow.AddDays(5).ToString("yyyy-MM-dd")));
        var classId = classes.GetProperty("items")[0].GetProperty("id").GetInt32();

        var response = await client.PostAsync("api/studio/class-bookings", Json($"{{\"classId\":{classId}}}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "birthDate");
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotTheCallersOwnIsNotFound()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/appointment-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task BookingForAShopperIsForAdministratorsOnly()
    {
        var body = Json("{\"shopper\":\"nobody@example.com\",\"classId\":1}");
        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/admin/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("api/studio/admin/class-bookings", Json("{\"shopper\":\"nobody@example.com\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.NotFound, admin.StatusCode);
    }
}
