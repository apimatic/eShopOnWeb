using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the real Mindbody sandbox (credentials from the Mindbody: section, i.e. user-secrets); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // "Nutrition Consultation", the sandbox site's online one-to-one session type.
    private const int SandboxAppointmentSessionType = 23;

    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<string> NewShopper()
    {
        using var scope = ProgramTest.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var name = $"studio-{Guid.NewGuid():N}@example.com";
        var created = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, "Pass@word1");
        Assert.IsTrue(created.Succeeded, string.Join(";", created.Errors.Select(e => e.Description)));
        return name;
    }

    private static object Details(string first) => new
    {
        firstName = first, lastName = "Shopper", homeLocationId = 1, addressLine1 = "1 Main St", city = "San Luis Obispo", state = "CA",
        postalCode = "93401", birthDate = "1990-04-05", mobilePhone = "8055550100", referredBy = "Google"
    };

    private static void AssertSiteOffset(string iso)
    {
        // Every time is an ISO-8601 date-time with a UTC offset (the studio's site is Pacific time: -08:00 or -07:00).
        StringAssert.Matches(iso, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?[+-]\d\d:\d\d$"));
        var t = DateTimeOffset.Parse(iso);
        Assert.IsTrue(t.Offset == TimeSpan.FromHours(-8) || t.Offset == TimeSpan.FromHours(-7), iso);
    }

    [TestMethod]
    public async Task RequiresAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsAttendableClassesForTheDefaultRangeWithSiteOffsets()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes in the next week");
        foreach (var c in classes)
        {
            AssertSiteOffset(c.GetProperty("startTime").GetString()!);
            AssertSiteOffset(c.GetProperty("endTime").GetString()!);
            Assert.IsTrue(c.GetProperty("endTime").GetDateTimeOffset() > c.GetProperty("startTime").GetDateTimeOffset());
            Assert.IsTrue(c.GetProperty("endTime").GetDateTimeOffset() > DateTimeOffset.UtcNow, "classes already over are not attendable");
            Assert.IsTrue(c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Null || c.GetProperty("spotsLeft").GetInt32() > 0);
            Assert.IsFalse(c.GetProperty("instructor").ValueKind == JsonValueKind.Object && c.GetProperty("instructor").TryGetProperty("email", out _));
        }
        var days = classes.Select(c => c.GetProperty("startTime").GetDateTimeOffset()).ToList();
        Assert.IsTrue(days.Max() < DateTimeOffset.UtcNow.AddDays(9), "default range is today and the following 7 days");
    }

    [TestMethod]
    public async Task RefusesAnInvertedRange()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-02-10&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace((await Json(response)).GetProperty("reason").GetString()));
    }

    [TestMethod]
    public async Task ListsSessionTimesPerDayWithOffsets()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken())
            .GetAsync($"api/studio/slots?sessionTypeId={SandboxAppointmentSessionType}&from=2030-03-09&to=2030-03-11");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var starts = slots.Select(s => s.GetProperty("startTime").GetString()!).ToList();
        starts.ForEach(AssertSiteOffset);
        Assert.AreEqual(3, starts.Select(s => s[..10]).Distinct().Count(), "every day in the range has times");
        var first = slots[0];
        Assert.AreEqual(30, (first.GetProperty("endTime").GetDateTimeOffset() - first.GetProperty("startTime").GetDateTimeOffset()).TotalMinutes);
        // 2030-03-10 is the spring-forward day in the studio's zone: the offset changes inside the range.
        Assert.IsTrue(starts.Any(s => s.EndsWith("-08:00")) && starts.Any(s => s.EndsWith("-07:00")), "DST offsets are real");
    }

    [TestMethod]
    public async Task RefusesAnUnknownSessionType()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-03-09&to=2030-03-10");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await As(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String || t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String));
        Assert.IsFalse(trainers.Any(t => t.TryGetProperty("defaultClassPayRate", out _)), "pay is never returned");
    }

    [TestMethod]
    public async Task NewShopperBooksCancelsAndRetriesSafely()
    {
        var shopper = await NewShopper();
        var shopperClient = As(ApiTokenHelper.GetUserToken(shopper));

        var list = await Json(await shopperClient.GetAsync("api/studio/classes"));
        var target = list.GetProperty("classes").EnumerateArray().First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Null || c.GetProperty("spotsLeft").GetInt32() > 2);
        var classId = target.GetProperty("id").GetInt32();

        // No details on a first booking: refused with a reason.
        var bare = await shopperClient.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, bare.StatusCode);

        // The app resends when it hears nothing: two identical requests at the same moment get the same success.
        var request = new { classId, client = Details("Booker") };
        var both = await Task.WhenAll(shopperClient.PostAsJsonAsync("api/studio/class-bookings", request), shopperClient.PostAsJsonAsync("api/studio/class-bookings", request));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var a = await Json(both[0]);
        var b = await Json(both[1]);
        Assert.AreEqual(a.GetProperty("bookingId").GetInt64(), b.GetProperty("bookingId").GetInt64());
        AssertSiteOffset(a.GetProperty("startTime").GetString()!);
        Assert.AreEqual(target.GetProperty("startTime").GetDateTimeOffset(), a.GetProperty("startTime").GetDateTimeOffset());
        var bookingId = a.GetProperty("bookingId").GetInt64();

        // A later retry still gets the same answer.
        var again = await shopperClient.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(bookingId, (await Json(again)).GetProperty("bookingId").GetInt64());

        // Someone else cannot cancel it.
        var stranger = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // The owner can, and a resent cancel is still a success.
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopperClient.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopperClient.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // Front desk places the same shopper back into the class.
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var placed = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper, classId });
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var placedId = (await Json(placed)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopperClient.DeleteAsync($"api/studio/class-bookings/{placedId}")).StatusCode);

        // A shopper who is not a studio client yet cannot be placed by the front desk.
        var other = await NewShopper();
        var refused = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = other, classId });
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [TestMethod]
    public async Task OnlyAdministratorsPlaceShoppers()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
