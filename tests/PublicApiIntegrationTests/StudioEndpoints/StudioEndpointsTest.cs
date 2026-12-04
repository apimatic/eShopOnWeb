using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox: the Mindbody:* settings come from user-secrets, nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string User => ApiTokenHelper.GetNormalUserToken();
    private static string Admin => ApiTokenHelper.GetAdminUserToken();

    [TestMethod]
    public async Task StudioRoutesNeedASignedInUser()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministratorsOnly()
    {
        var shopper = Client(User);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);
        var book = await shopper.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopperUserName = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, book.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayPlusSevenDaysWithOffsets()
    {
        var response = await Client(User).GetAsync("/api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var from = DateOnly.Parse(doc.RootElement.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(doc.RootElement.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            StringAssert.Matches(start, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d[+-]\d\d:\d\d$"));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(start));
            Assert.IsFalse(c.TryGetProperty("clients", out _), "other clients' data must never be exposed");
        }
    }

    [TestMethod]
    public async Task ReversedOrUnparsableRangeIsRefusedWith400()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Client(User).GetAsync("/api/studio/classes?from=2026-12-10&to=2026-12-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Client(User).GetAsync("/api/studio/classes?from=nonsense")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRangeWithStartAndEnd()
    {
        var response = await Client(User).GetAsync("/api/studio/slots?sessionTypeId=23&from=2027-03-14&to=2027-03-15");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        // 2027-03-14 is the day US clocks go forward: the offset follows the site zone, never the host's
        var offsets = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!).Offset).Distinct().ToList();
        Assert.IsTrue(offsets.All(o => o == TimeSpan.FromHours(-7) || o == TimeSpan.FromHours(-8)));
        var first = slots[0];
        Assert.AreEqual(TimeSpan.FromMinutes(30),
            DateTimeOffset.Parse(first.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!));
    }

    [TestMethod]
    public async Task SlotsForAnUnknownSessionTypeAre404()
    {
        var response = await Client(User).GetAsync("/api/studio/slots?sessionTypeId=987654&from=2027-03-14&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersCarryContactDetailsForAdministrators()
    {
        var response = await Client(Admin).GetAsync("/api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);
        Assert.IsFalse(doc.RootElement.GetProperty("partial").GetBoolean());
    }

    [TestMethod]
    public async Task CancellingABookingThatIsNotTheCallersIs404()
    {
        var response = await Client(User).DeleteAsync("/api/studio/class-bookings/123456789");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TheSameBookingTwiceAtOnceGivesOneBookingAndTheSameAnswer()
    {
        var shopper = Client(User);
        var list = await shopper.GetFromJsonAsync<JsonElement>("/api/studio/classes");
        var target = list.GetProperty("classes").EnumerateArray().First();
        var body = new
        {
            classId = target.GetProperty("id").GetInt32(),
            homeLocationId = 1, firstName = "Demo", lastName = "Shopper", addressLine1 = "1 Main St", city = "San Luis Obispo",
            state = "CA", postalCode = "93401", dateOfBirth = "1990-05-17", mobilePhone = "8055550101", referredBy = "Google",
        };

        var both = await Task.WhenAll(shopper.PostAsJsonAsync("/api/studio/class-bookings", body), shopper.PostAsJsonAsync("/api/studio/class-bookings", body));
        Assert.IsTrue(both.All(r => r.StatusCode == HttpStatusCode.Created), string.Join(",", both.Select(r => r.StatusCode)));
        var ids = await Task.WhenAll(both.Select(async r => (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetString()));
        Assert.AreEqual(ids[0], ids[1]);

        var cancels = await Task.WhenAll(shopper.DeleteAsync($"/api/studio/class-bookings/{ids[0]}"), shopper.DeleteAsync($"/api/studio/class-bookings/{ids[0]}"));
        Assert.IsTrue(cancels.All(r => r.StatusCode == HttpStatusCode.OK), string.Join(",", cancels.Select(r => r.StatusCode)));
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"/api/studio/class-bookings/{ids[0]}")).StatusCode);
    }

    [TestMethod]
    public void SiteLocalTimesGetTheSiteOffsetOfThatInstant()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        // the wire value has no offset: the clock part is the site's, whatever the host zone is
        var winter = StudioTime.FromSiteLocal(new DateTime(2026, 12, 6, 7, 0, 0, DateTimeKind.Unspecified), la);
        var summer = StudioTime.FromSiteLocal(new DateTime(2026, 7, 6, 7, 0, 0, DateTimeKind.Unspecified), la);
        Assert.AreEqual("2026-12-06T07:00:00-08:00", StudioTime.Iso(winter));
        Assert.AreEqual("2026-07-06T07:00:00-07:00", StudioTime.Iso(summer));
    }

    [TestMethod]
    public void RequestTimesAreSentAsTheSiteClockWithZeroOffset()
    {
        var wire = StudioTime.Wire(new DateTime(2026, 12, 7, 10, 0, 0));
        Assert.AreEqual(TimeSpan.Zero, wire.Offset);
        Assert.AreEqual(10, wire.Hour);
    }
}
