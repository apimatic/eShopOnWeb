using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Talks to the real Mindbody sandbox through the real app. Skipped (not faked) without credentials.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$");

    private const string Onboarding =
        "\"homeLocationId\":1,\"address\":\"1 Main St\",\"city\":\"San Luis Obispo\",\"state\":\"CA\",\"postalCode\":\"93401\"," +
        "\"birthDate\":\"1990-04-23\",\"mobilePhone\":\"8055550100\",\"referralSource\":\"Google\"";

    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static void RequireSandbox()
    {
        if (!ProgramTest.HasSandboxCredentials) Assert.Inconclusive("MINDBODY_* sandbox environment variables are not set.");
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task StudioRoutesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenToShoppers()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/studio/admin/class-bookings", Json("{\"shopper\":\"x\",\"classId\":1}"))).StatusCode);
    }

    [TestMethod]
    public void HostRefusesToStartWithoutMindbodySettings()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = "",
                ["Mindbody:SiteId"] = " ",
                ["Mindbody:Username"] = "",
                ["Mindbody:Password"] = "",
            })));
        Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayPlusSevenDaysWithOffsetTimes()
    {
        RequireSandbox();
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await Read(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
        }
        var days = classes.Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!).Date).Distinct().Count();
        Assert.IsTrue(days <= 8, "today and the following 7 days only");
    }

    [TestMethod]
    public async Task ClassesRejectBackwardsRangeAndGarbage()
    {
        RequireSandbox();
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/classes?from=nonsense")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsCarryTheSiteOffsetOfEachDay()
    {
        RequireSandbox();
        // 8 March 2026: the studio clocks go forward, so the offset changes within the range.
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=23&from=2026-03-07&to=2026-03-08");
        if (response.StatusCode == HttpStatusCode.NotFound) Assert.Inconclusive("The sandbox site has no session type 23.");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Read(response)).GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(slots.Any(s => s.StartsWith("2026-03-07") && s.EndsWith("-08:00")));
        Assert.IsTrue(slots.Any(s => s.StartsWith("2026-03-08") && s.EndsWith("-07:00")));
        Assert.IsTrue(slots.All(s => IsoWithOffset.IsMatch(s)));
    }

    [TestMethod]
    public async Task SlotsRejectMissingAndUnknownSessionTypes()
    {
        RequireSandbox();
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots?from=2026-03-07&to=2026-03-08")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("api/studio/slots?sessionTypeId=987654&from=2026-03-07&to=2026-03-08")).StatusCode);
    }

    [TestMethod]
    public async Task AdminSeesTrainersWithContactFields()
    {
        RequireSandbox();
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var trainers = (await Read(response)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        foreach (var field in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode" })
            Assert.IsTrue(trainers[0].TryGetProperty(field, out _), field);
    }

    [TestMethod]
    public async Task ClassBookingIsIdempotentAndCancellable()
    {
        RequireSandbox();
        var shopper = Shopper();
        var classId = await FirstClassId(shopper, daysAhead: 6);
        var body = $"{{\"classId\":{classId},{Onboarding}}}";

        var first = await shopper.PostAsync("api/studio/class-bookings", Json(body));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var bookingId = (await Read(first)).GetProperty("bookingId").GetInt64();

        // The app re-sends when it hears nothing: same booking, and a success.
        var again = await shopper.PostAsync("api/studio/class-bookings", Json(body));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(bookingId, (await Read(again)).GetProperty("bookingId").GetInt64());

        // Someone else's cancel is refused; the owner's works, and works again.
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task AdminBooksAShopperIntoAClass()
    {
        RequireSandbox();
        var shopper = Shopper();
        var classId = await FirstClassId(shopper, daysAhead: 5);
        var response = await Admin().PostAsync("api/studio/admin/class-bookings",
            Json($"{{\"shopper\":\"demouser-ada781@microsoft.com\",\"classId\":{classId},{Onboarding}}}"));
        Assert.IsTrue(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var bookingId = (await Read(response)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        var unknown = await Admin().PostAsync("api/studio/admin/class-bookings", Json($"{{\"shopper\":\"nobody@example.com\",\"classId\":{classId}}}"));
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    private static async Task<int> FirstClassId(HttpClient client, int daysAhead)
    {
        var day = DateTime.UtcNow.AddDays(daysAhead).ToString("yyyy-MM-dd");
        var response = await client.GetAsync($"api/studio/classes?from={day}&to={day}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await Read(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox has classes that day");
        return classes[^1].GetProperty("id").GetInt32();
    }
}
