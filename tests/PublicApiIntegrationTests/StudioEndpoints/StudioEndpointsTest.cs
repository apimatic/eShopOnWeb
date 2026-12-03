using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox (no stubs); skipped when the sandbox environment variables are absent.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient As(string token)
    {
        var c = ProgramTest.NewClient;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static void NeedSandbox()
    {
        if (!ProgramTest.HasStudioSandbox) Assert.Inconclusive("Mindbody sandbox settings are not in the environment.");
    }

    private static async Task<(string UserName, string Token)> NewShopperAsync(bool confirmedEmail = true)
    {
        using var scope = ProgramTest.Application.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var name = $"studio-test-{Guid.NewGuid():N}@example.com";
        var result = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name, EmailConfirmed = confirmedEmail }, "Pass@word1!");
        Assert.IsTrue(result.Succeeded, string.Join(";", result.Errors.Select(e => e.Description)));
        return (name, ApiTokenHelper.CreateToken(name, Array.Empty<string>()));
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<JsonElement>());

    private static readonly object NewClientDetails = new
    {
        homeLocationId = 1, addressLine1 = "1 Main St", city = "San Luis Obispo", state = "CA", postalCode = "93401",
        birthDate = "1990-05-01", mobilePhone = "8055551234", referredBy = "Google"
    };

    private static string Day(int ahead) => DateTime.UtcNow.AddDays(ahead).ToString("yyyy-MM-dd");

    // ---------------------------------------------------------------- access

    [TestMethod]
    public async Task Studio_endpoints_need_a_token_and_admin_endpoints_the_administrator_role()
    {
        var anon = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anon.GetAsync("api/studio/slots?sessionTypeId=1&from=2030-01-01&to=2030-01-02")).StatusCode);
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 })).StatusCode);
    }

    // ---------------------------------------------------------------- 1. classes

    [TestMethod]
    public async Task Classes_default_to_today_and_the_next_7_days_with_offset_times()
    {
        NeedSandbox();
        var r = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        var body = await JsonOf(r);
        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            // an ISO-8601 date-time that carries its UTC offset
            var start = DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!);
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d([+-]\d\d:\d\d|Z)$"));
            Assert.IsTrue(end > start);
            Assert.IsTrue(end > DateTimeOffset.UtcNow, "classes that are over are not listed");
        }
    }

    [TestMethod]
    public async Task Classes_reject_a_bad_range()
    {
        NeedSandbox();
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/classes?from=tomorrow")).StatusCode);
    }

    // ---------------------------------------------------------------- 2. session times

    [TestMethod]
    public async Task Slots_list_the_start_times_of_each_day_in_the_range()
    {
        NeedSandbox();
        var shopper = As(ApiTokenHelper.GetNormalUserToken());
        var r = await shopper.GetAsync($"api/studio/slots?sessionTypeId=23&from={Day(10)}&to={Day(12)}");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var slots = (await JsonOf(r)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count();
        Assert.AreEqual(3, days);
        foreach (var s in slots)
            Assert.AreEqual(30, (DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!) - DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)).TotalMinutes);

        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync($"api/studio/slots?sessionTypeId=987654&from={Day(10)}&to={Day(10)}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots?sessionTypeId=23&from=2030-01-01&to=2031-12-31")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02")).StatusCode);
    }

    // ---------------------------------------------------------------- 5. trainers

    [TestMethod]
    public async Task Admin_sees_trainers_with_contact_details()
    {
        NeedSandbox();
        var r = await As(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var trainers = (await JsonOf(r)).GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String || t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String));
    }

    // ---------------------------------------------------------------- 3 + 4. class booking, retries, cancel

    private static async Task<int> BookableClassIdAsync(HttpClient c)
    {
        var body = await JsonOf(await c.GetAsync($"api/studio/classes?from={Day(2)}&to={Day(6)}"));
        var cls = body.GetProperty("classes").EnumerateArray().First(x => x.GetProperty("spotsLeft").GetInt32() > 2);
        return cls.GetProperty("classId").GetInt32();
    }

    [TestMethod]
    public async Task First_booking_needs_the_new_client_details()
    {
        NeedSandbox();
        var (_, token) = await NewShopperAsync();
        var c = As(token);
        var classId = await BookableClassIdAsync(c);
        var r = await c.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "homeLocationId");
        var r2 = await c.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, r2.StatusCode);
    }

    [TestMethod]
    public async Task A_retried_class_booking_books_once_and_cancel_is_owned_and_repeatable()
    {
        NeedSandbox();
        var (userName, token) = await NewShopperAsync();
        var c = As(token);
        var classId = await BookableClassIdAsync(c);

        // the mobile app asks again when it gets no answer: two requests at once
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => c.PostAsJsonAsync("api/studio/class-bookings", new { classId, newClient = NewClientDetails })));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var a = await JsonOf(both[0]);
        var b = await JsonOf(both[1]);
        Assert.AreEqual(a.GetProperty("bookingId").GetInt64(), b.GetProperty("bookingId").GetInt64());
        StringAssert.Matches(a.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$"));

        using (var scope = ProgramTest.Application.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync(userName);
            Assert.AreEqual(1, await db.StudioClients.CountAsync(x => x.UserId == user!.Id && x.Status == "Ready"));
            Assert.AreEqual(1, await db.StudioBookings.CountAsync(x => x.UserId == user!.Id));
        }

        // a later request answers with the same booking, with no new details needed
        var again = await c.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(a.GetProperty("bookingId").GetInt64(), (await JsonOf(again)).GetProperty("bookingId").GetInt64());

        var bookingId = a.GetProperty("bookingId").GetInt64();

        // someone else's booking cannot be cancelled
        var (_, otherToken) = await NewShopperAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, (await As(otherToken).DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await c.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);

        // cancel twice at once, then once more: always the same success
        var cancels = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => c.DeleteAsync($"api/studio/class-bookings/{bookingId}")));
        foreach (var r in cancels) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await c.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // and the place can be booked again
        var rebook = await c.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, rebook.StatusCode, await rebook.Content.ReadAsStringAsync());
        var rebookId = (await JsonOf(rebook)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.OK, (await c.DeleteAsync($"api/studio/class-bookings/{rebookId}")).StatusCode);
    }

    // ---------------------------------------------------------------- 6. front desk

    [TestMethod]
    public async Task Front_desk_books_a_shopper_who_has_a_studio_profile()
    {
        NeedSandbox();
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var (userName, token) = await NewShopperAsync();
        var shopper = As(token);

        var unknown = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody@example.com", classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        var noProfile = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = userName, classId = 1 });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, noProfile.StatusCode);

        var classIds = (await JsonOf(await shopper.GetAsync($"api/studio/classes?from={Day(2)}&to={Day(6)}")))
            .GetProperty("classes").EnumerateArray().Where(x => x.GetProperty("spotsLeft").GetInt32() > 2).Select(x => x.GetProperty("classId").GetInt32()).Take(2).ToList();
        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = classIds[0], newClient = NewClientDetails });
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());

        var placed = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = userName, classId = classIds[1] })));
        foreach (var r in placed) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var id = (await JsonOf(placed[0])).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(id, (await JsonOf(placed[1])).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = userName, classId = 1 })).StatusCode);

        // clean up in the sandbox
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{(await JsonOf(first)).GetProperty("bookingId").GetInt64()}")).StatusCode);
    }

    // ---------------------------------------------------------------- 3b + 4b. appointments

    [TestMethod]
    public async Task An_appointment_can_be_booked_once_and_cancelled()
    {
        NeedSandbox();
        var (_, token) = await NewShopperAsync();
        var c = As(token);
        var slots = (await JsonOf(await c.GetAsync($"api/studio/slots?sessionTypeId=23&from={Day(14)}&to={Day(14)}"))).GetProperty("slots").EnumerateArray()
            .Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(slots.Count > 0);

        // not every listed time has a free trainer: take the first the studio will book
        JsonElement? booked = null;
        foreach (var start in slots.Skip(2).Take(6))
        {
            var attempt = await c.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 23, locationId = 1, startTime = start, newClient = NewClientDetails });
            var text = await attempt.Content.ReadAsStringAsync();
            if (attempt.StatusCode == HttpStatusCode.OK) { booked = JsonDocument.Parse(text).RootElement.Clone(); break; }
            Assert.AreEqual(HttpStatusCode.Conflict, attempt.StatusCode, text);
        }
        Assert.IsNotNull(booked, "no listed time could be booked");
        var id = booked!.Value.GetProperty("bookingId").GetInt64();
        var startTime = booked.Value.GetProperty("startTime").GetString();

        var repeat = await c.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 23, locationId = 1, startTime });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode, await repeat.Content.ReadAsStringAsync());
        Assert.AreEqual(id, (await JsonOf(repeat)).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.OK, (await c.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await c.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
    }
}
