using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests talk to the real Mindbody sandbox (credentials from the environment, never from the repo):
/// nothing is stubbed. They book and cancel real places in the sandbox studio.
/// </summary>
[TestClass]
public class StudioEndpointsTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static string _shopper = string.Empty;
    private static string _shopperToken = string.Empty;
    private static string _otherToken = string.Empty;
    private static readonly string AdminToken = ApiTokenHelper.GetAdminUserToken();

    private const string NewClientDetails =
        "\"homeLocationId\":1,\"firstName\":\"Test\",\"lastName\":\"Shopper\",\"streetAddress\":\"1 Main St\"," +
        "\"city\":\"Austin\",\"state\":\"TX\",\"postalCode\":\"78701\",\"dateOfBirth\":\"1990-05-01\"," +
        "\"mobilePhone\":\"5125550123\",\"referredBy\":\"Google\"";

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext context)
    {
        _ = ProgramTest.NewClient; // starts the host and seeds the identity store
        var suffix = Guid.NewGuid().ToString("N")[..10];
        _shopper = $"studio-shopper-{suffix}@example.com";
        var other = $"studio-other-{suffix}@example.com";
        using var scope = ProgramTest.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        foreach (var name in new[] { _shopper, other })
        {
            var result = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(result.Succeeded, "could not create the test shopper");
        }

        _shopperToken = ApiTokenHelper.GetToken(_shopper);
        _otherToken = ApiTokenHelper.GetToken(other);
    }

    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    // ------------------------------------------------------------------ access

    [TestMethod]
    public async Task EveryEndpointNeedsASignedInCaller()
    {
        var anon = Client(null);
        foreach (var url in new[] { "api/studio/classes", "api/studio/slots?sessionTypeId=23&from=2030-01-01&to=2030-01-02", "api/studio/admin/trainers" })
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync(url)).StatusCode, url);
        }

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.PostAsync("api/studio/class-bookings", Body("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.DeleteAsync($"api/studio/class-bookings/{Guid.NewGuid()}")).StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var shopper = Client(_shopperToken);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await shopper.PostAsync("api/studio/admin/class-bookings", Body("{\"shopper\":\"x\",\"classId\":1}"))).StatusCode);
    }

    [TestMethod]
    public async Task AdministratorSeesTrainersWithContactDetails()
    {
        var response = await Client(AdminToken).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0, "the sandbox studio has trainers");
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        Assert.IsTrue(trainers.All(t => t.TryGetProperty("email", out _) && t.TryGetProperty("mobilePhone", out _) && t.TryGetProperty("address", out _)));
        Assert.IsTrue(trainers.Any(t => t.GetProperty("address").ValueKind == JsonValueKind.String), "contact details are included");
    }

    // ------------------------------------------------------------------ classes and session times

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNextSevenDays_WithOffsetTimes()
    {
        var response = await Client(_shopperToken).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);

        DateTimeOffset? first = null;
        foreach (var c in classes)
        {
            var startText = c.GetProperty("startTime").GetString()!;
            var endText = c.GetProperty("endTime").GetString()!;
            StringAssert.Matches(startText, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$"));
            StringAssert.Matches(endText, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$"));
            var start = DateTimeOffset.Parse(startText);
            Assert.IsTrue(DateTimeOffset.Parse(endText) > start);
            Assert.IsTrue(DateTimeOffset.Parse(endText) > DateTimeOffset.UtcNow, "classes that are over are not listed");
            first ??= start;
        }

        var last = classes.Select(c => DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!)).Max();
        Assert.IsTrue(last <= DateTimeOffset.UtcNow.AddDays(9), "no more than the 8 days of the default range");
    }

    [TestMethod]
    public async Task ClassesCanBeListedForARange_AndABadRangeIsRefused()
    {
        var client = Client(_shopperToken);
        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await client.GetAsync($"api/studio/classes?from={from}&to={from}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        foreach (var c in body.GetProperty("classes").EnumerateArray())
        {
            Assert.AreEqual(from, c.GetProperty("startTime").GetString()![..10], "only classes on the requested day");
        }

        var bad = await client.GetAsync("api/studio/classes?from=2030-02-01&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        StringAssert.Contains(await bad.Content.ReadAsStringAsync(), "must not be before");
    }

    [TestMethod]
    public async Task SessionTimesAreListedForEveryDayBetweenTwoDates()
    {
        var client = Client(_shopperToken);
        var day1 = DateTime.UtcNow.AddDays(10);
        var from = day1.ToString("yyyy-MM-dd");
        var to = day1.AddDays(2).ToString("yyyy-MM-dd");
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId=23&from={from}&to={to}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await ReadAsync(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);

        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        Assert.AreEqual(3, days.Count, "every day in the range has times, whether or not a trainer is free");
        foreach (var s in slots)
        {
            var start = DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!);
            Assert.AreEqual(TimeSpan.FromMinutes(30), end - start, "the session type is 30 minutes long");
            Assert.AreEqual(start.Offset, end.Offset);
        }
    }

    [TestMethod]
    public async Task SessionTimesRefuseUnknownTypesAndBadRanges()
    {
        var client = Client(_shopperToken);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=23")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=23&from=2030-01-01&to=2031-01-01")).StatusCode);
    }

    // ------------------------------------------------------------------ bookings

    private static async Task<List<(int Id, DateTimeOffset Start)>> BookableClassesAsync()
    {
        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd");
        var body = await ReadAsync(await Client(_shopperToken).GetAsync($"api/studio/classes?from={from}&to={to}"));
        return body.GetProperty("classes").EnumerateArray()
            .Where(c => c.GetProperty("maxCapacity").ValueKind == JsonValueKind.Number &&
                        c.GetProperty("totalBooked").GetInt32() + 1 < c.GetProperty("maxCapacity").GetInt32())
            .Select(c => (c.GetProperty("id").GetInt32(), DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!)))
            .ToList();
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var classes = await BookableClassesAsync();
        var response = await Client(_otherToken).PostAsync("api/studio/class-bookings", Body($"{{\"classId\":{classes[0].Id}}}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(text, "streetAddress");
        StringAssert.Contains(text, "dateOfBirth");

        var bad = await Client(_otherToken).PostAsync("api/studio/class-bookings",
            Body($"{{\"classId\":{classes[0].Id},{NewClientDetails.Replace("\"Google\"", "\"Carrier pigeon\"")}}}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        StringAssert.Contains(await bad.Content.ReadAsStringAsync(), "referredBy");

        var unknownClass = await Client(_otherToken).PostAsync("api/studio/class-bookings", Body($"{{\"classId\":2000000000,{NewClientDetails}}}"));
        Assert.AreEqual(HttpStatusCode.NotFound, unknownClass.StatusCode);
    }

    [TestMethod]
    public async Task ShopperBooksAndCancelsAClass_RepeatsAreHarmless_AndOthersCannotCancel()
    {
        var classes = await BookableClassesAsync();
        Assert.IsTrue(classes.Count >= 2, "the sandbox timetable has classes to book");
        var shopper = Client(_shopperToken);
        var request = $"{{\"classId\":{classes[0].Id},{NewClientDetails}}}";

        var first = await shopper.PostAsync("api/studio/class-bookings", Body(request));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await ReadAsync(first);
        var bookingId = booking.GetProperty("bookingId").GetGuid();
        Assert.AreEqual("booked", booking.GetProperty("status").GetString());
        Assert.AreEqual(classes[0].Start, DateTimeOffset.Parse(booking.GetProperty("startTime").GetString()!));

        // the app sends it again when it gets no answer in time: the same success, not a second booking or an error
        var retry = await shopper.PostAsync("api/studio/class-bookings", Body(request));
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(bookingId, (await ReadAsync(retry)).GetProperty("bookingId").GetGuid());

        // two at once
        var both = await Task.WhenAll(shopper.PostAsync("api/studio/class-bookings", Body(request)), shopper.PostAsync("api/studio/class-bookings", Body(request)));
        Assert.IsTrue(both.All(r => r.StatusCode == HttpStatusCode.OK));

        // somebody else's booking is answered like an unknown one
        var foreign = await Client(_otherToken).DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, foreign.StatusCode);
        var wrongKind = await shopper.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, wrongKind.StatusCode);

        // the studio profile now exists: the staff can place the shopper in another class
        var admin = Client(AdminToken);
        var placed = await admin.PostAsync("api/studio/admin/class-bookings", Body($"{{\"shopper\":\"{_shopper}\",\"classId\":{classes[1].Id}}}"));
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var placedId = (await ReadAsync(placed)).GetProperty("bookingId").GetGuid();
        var missing = await admin.PostAsync("api/studio/admin/class-bookings", Body($"{{\"shopper\":\"nobody-{Guid.NewGuid():N}@example.com\",\"classId\":{classes[1].Id}}}"));
        Assert.AreEqual(HttpStatusCode.Conflict, missing.StatusCode);

        foreach (var id in new[] { bookingId, placedId })
        {
            var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{id}");
            Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
            Assert.AreEqual("cancelled", (await ReadAsync(cancel)).GetProperty("status").GetString());
            var again = await shopper.DeleteAsync($"api/studio/class-bookings/{id}");
            Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, "cancelling twice is harmless");
        }

        // a cancelled place can be booked again, and cancelled again
        var rebook = await shopper.PostAsync("api/studio/class-bookings", Body($"{{\"classId\":{classes[0].Id}}}"));
        Assert.AreEqual(HttpStatusCode.OK, rebook.StatusCode, await rebook.Content.ReadAsStringAsync());
        var rebookId = (await ReadAsync(rebook)).GetProperty("bookingId").GetGuid();
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{rebookId}")).StatusCode);
    }

    [TestMethod]
    public async Task ShopperBooksAndCancelsAOneToOneSession()
    {
        var shopper = Client(_shopperToken);
        const string type = "23";
        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(5).ToString("yyyy-MM-dd");
        var slots = (await ReadAsync(await shopper.GetAsync($"api/studio/slots?sessionTypeId={type}&from={from}&to={to}")))
            .GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();

        JsonElement? booked = null;
        string? startText = null;
        foreach (var slot in slots.Take(80))
        {
            var response = await shopper.PostAsync("api/studio/appointment-bookings",
                Body($"{{\"sessionTypeId\":{type},\"startTime\":\"{slot}\",{NewClientDetails}}}"));
            if (response.StatusCode == HttpStatusCode.OK)
            {
                booked = await ReadAsync(response);
                startText = slot;
                break;
            }

            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        Assert.IsNotNull(booked, "a trainer is free at one of the session times");
        var id = booked.Value.GetProperty("bookingId").GetGuid();
        Assert.AreEqual(DateTimeOffset.Parse(startText!), DateTimeOffset.Parse(booked.Value.GetProperty("startTime").GetString()!));

        // the same instant written with another offset is the same booking
        var asUtc = DateTimeOffset.Parse(startText!).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss'Z'");
        var retry = await shopper.PostAsync("api/studio/appointment-bookings", Body($"{{\"sessionTypeId\":{type},\"startTime\":\"{asUtc}\"}}"));
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode, await retry.Content.ReadAsStringAsync());
        Assert.AreEqual(id, (await ReadAsync(retry)).GetProperty("bookingId").GetGuid());

        Assert.AreEqual(HttpStatusCode.NotFound, (await Client(_otherToken).DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
        var cancel = await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("cancelled", (await ReadAsync(cancel)).GetProperty("status").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
    }
}
