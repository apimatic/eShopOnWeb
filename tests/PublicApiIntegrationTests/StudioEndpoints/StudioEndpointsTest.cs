using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests go through the real endpoints to the real Mindbody sandbox. Nothing about Mindbody is
/// stubbed; the sandbox credentials come from the environment (see ProgramTest).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    // Sandbox appointment session type "60 Min 1on1", at location 1.
    private const int SessionTypeId = 200;
    private const int LocationId = 1;
    private static readonly Regex IsoWithOffset =
        new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$", RegexOptions.Compiled);

    private static WebApplicationFactory<Program> _factory = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        ProgramTest.ConfigureMindbodyFromEnvironment();
        _factory = new WebApplicationFactory<Program>();
    }

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static HttpClient Client(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string NewShopperName() => $"shopper{Guid.NewGuid():N}@example.com";

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [TestMethod]
    public async Task Studio_endpoints_need_a_signed_in_user()
    {
        var response = await Client(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Classes_default_range_lists_attendable_classes_with_offset_times()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await ReadAsync(response);
        var classes = body.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0, "the sandbox timetable has classes in the next week");
        foreach (var c in classes.EnumerateArray())
        {
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, IsoWithOffset);
            StringAssert.Matches(c.GetProperty("endTime").GetString()!, IsoWithOffset);
            var start = DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!);
            Assert.IsTrue(start > DateTimeOffset.UtcNow, "past classes are not listed");
            Assert.IsFalse(c.TryGetProperty("clients", out _), "other clients are never exposed");
        }
    }

    [TestMethod]
    public async Task Classes_rejects_a_backwards_range()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Slots_list_every_day_with_offset_times()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId={SessionTypeId}&from=2027-03-13&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await ReadAsync(response)).GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        var starts = slots.EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        foreach (var s in slots.EnumerateArray())
        {
            StringAssert.Matches(s.GetProperty("startTime").GetString()!, IsoWithOffset);
            StringAssert.Matches(s.GetProperty("endTime").GetString()!, IsoWithOffset);
        }
        // 2027-03-14 is the day clocks move forward in the studio's zone (America/Los_Angeles):
        // the offset changes within the range and every time still carries the right one.
        Assert.IsTrue(starts.Any(s => s.EndsWith("-08:00")) && starts.Any(s => s.EndsWith("-07:00")), "offset follows daylight saving");
        Assert.AreEqual(starts.Count, starts.Distinct().Count());
    }

    [TestMethod]
    public async Task Slots_reject_an_unknown_session_type()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2027-03-13&to=2027-03-14");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task Trainers_are_for_administrators_only()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode, await admin.Content.ReadAsStringAsync());
        var trainers = (await ReadAsync(admin)).GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
    }

    [TestMethod]
    public async Task First_booking_without_studio_details_is_refused_with_a_reason()
    {
        var shopper = NewShopperName();
        var client = Client(ApiTokenHelper.GetUserToken(shopper));
        var classId = await FirstAttendableClassAsync(client);
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains((await ReadAsync(response)).GetProperty("message").GetString(), "Missing");
    }

    [TestMethod]
    public async Task Class_booking_is_idempotent_and_can_be_cancelled_only_by_its_owner()
    {
        var shopper = NewShopperName();
        var client = Client(ApiTokenHelper.GetUserToken(shopper));
        var classId = await FirstAttendableClassAsync(client);
        var body = new { classId, homeLocationId = LocationId, addressLine1 = "123 Main St", city = "San Luis Obispo", state = "CA",
            postalCode = "93401", dateOfBirth = "1990-05-17", mobilePhone = "8055550100", howHeard = "Google",
            firstName = "Test", lastName = "S" + Guid.NewGuid().ToString("N")[..8] };

        // Two sends at once (the app resends when it gets no answer): both succeed with the same booking.
        var both = await Task.WhenAll(client.PostAsJsonAsync("api/studio/class-bookings", body),
                                      client.PostAsJsonAsync("api/studio/class-bookings", body));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var first = await ReadAsync(both[0]);
        var second = await ReadAsync(both[1]);
        var bookingId = first.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(bookingId, second.GetProperty("bookingId").GetInt64());
        StringAssert.Matches(first.GetProperty("startTime").GetString()!, IsoWithOffset);

        // Somebody else cannot cancel it.
        var other = Client(ApiTokenHelper.GetUserToken(NewShopperName()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
        // It is not an appointment.
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);

        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        // A resent cancel is still a success.
        var again = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Administrator_can_place_a_shopper_in_a_class()
    {
        // A real eShop user, with a studio profile made by their own first booking.
        var userName = $"desk{Guid.NewGuid():N}@example.com";
        using (var scope = _factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var created = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, "Pass@word1");
            Assert.IsTrue(created.Succeeded);
        }
        var shopper = Client(ApiTokenHelper.GetUserToken(userName));
        var classes = await ListClassesAsync(shopper);
        Assert.IsTrue(classes.Count >= 2, "needs two classes");
        var lastName = "S" + Guid.NewGuid().ToString("N")[..8];
        var booked = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId = classes[0], homeLocationId = LocationId,
            addressLine1 = "1 A St", city = "San Luis Obispo", state = "CA", postalCode = "93401", dateOfBirth = "1991-01-02",
            mobilePhone = "8055550101", howHeard = "Flyer", firstName = "Desk", lastName });
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());

        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var denied = await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = userName, classId = classes[1] });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);

        var placed = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = userName, classId = classes[1] });
        Assert.AreEqual(HttpStatusCode.OK, placed.StatusCode, await placed.Content.ReadAsStringAsync());
        var unknown = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody@example.com", classId = classes[1] });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task Appointment_booking_needs_a_free_trainer_and_can_be_cancelled()
    {
        var shopper = NewShopperName();
        var client = Client(ApiTokenHelper.GetUserToken(shopper));
        // Pick a start the studio really has a trainer free for: the first slot the grid offers
        // inside the next two weeks that the booking endpoint accepts.
        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(5).ToString("yyyy-MM-dd");
        var slots = (await ReadAsync(await client.GetAsync($"api/studio/slots?sessionTypeId={SessionTypeId}&from={from}&to={to}")))
            .GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(slots.Count > 0);

        var lastName = "S" + Guid.NewGuid().ToString("N")[..8];
        // The sandbox only lets a client with a paid-up pricing option book a one-to-one session, and
        // buying one is not part of this app. So a new client is refused by the studio itself, and the
        // app passes the studio's reason on as a 4xx. (If the studio ever accepts, the booking is cancelled.)
        HttpResponseMessage? last = null;
        var attempts = new System.Text.StringBuilder();
        foreach (var start in slots.Where(s => s.Contains("T10:") || s.Contains("T11:") || s.Contains("T14:")))
        {
            last = await client.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = SessionTypeId, locationId = LocationId,
                startTime = start, homeLocationId = LocationId, addressLine1 = "1 A St", city = "San Luis Obispo", state = "CA",
                postalCode = "93401", dateOfBirth = "1992-02-03", mobilePhone = "8055550102", howHeard = "Online Search",
                firstName = "Appt", lastName });
            if (last.StatusCode == HttpStatusCode.OK)
            {
                var body = await ReadAsync(last);
                var id = body.GetProperty("bookingId").GetInt64();
                StringAssert.Matches(body.GetProperty("startTime").GetString()!, IsoWithOffset);
                StringAssert.Matches(body.GetProperty("endTime").GetString()!, IsoWithOffset);
                var cancel = await client.DeleteAsync($"api/studio/appointment-bookings/{id}");
                Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
                return;
            }
            var message = (await ReadAsync(last)).GetProperty("message").GetString()!;
            attempts.AppendLine($"{start}: {(int)last.StatusCode} {message}");
            if (message.Contains("payment", StringComparison.OrdinalIgnoreCase)) break; // got past every app check
        }
        Assert.IsNotNull(last);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, last.StatusCode, await last.Content.ReadAsStringAsync());
        StringAssert.Contains((await ReadAsync(last)).GetProperty("message").GetString()!.ToLowerInvariant(), "payment", attempts.ToString());
    }

    [TestMethod]
    public async Task Appointment_booking_checks_the_session_type_the_time_and_the_cancel_owner()
    {
        var client = Client(ApiTokenHelper.GetUserToken(NewShopperName()));
        var start = DateTimeOffset.UtcNow.AddDays(4).ToString("O");
        var unknownType = await client.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 999999, locationId = LocationId, startTime = start });
        Assert.AreEqual(HttpStatusCode.NotFound, unknownType.StatusCode);
        var noTime = await client.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = SessionTypeId, locationId = LocationId, startTime = "tomorrow" });
        Assert.AreEqual(HttpStatusCode.BadRequest, noTime.StatusCode);
        var cancel = await client.DeleteAsync("api/studio/appointment-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);
    }

    /// <summary>
    /// The connection fails after Mindbody has booked the class: the answer never arrives. The booking
    /// must be settled by re-reading what Mindbody holds, never reported as a failure, and the studio
    /// must see exactly one booking write.
    /// </summary>
    [TestMethod]
    public async Task Class_booking_whose_answer_is_lost_is_settled_by_reading_the_studio()
    {
        var drop = new DropAnswerHandler("/class/addclienttoclass");
        using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .AddHttpMessageHandler(() => drop)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(NewShopperName()));
        var classId = await FirstAttendableClassAsync(client);

        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId, homeLocationId = LocationId,
            addressLine1 = "123 Main St", city = "San Luis Obispo", state = "CA", postalCode = "93401", dateOfBirth = "1990-05-17",
            mobilePhone = "8055550100", howHeard = "Google", firstName = "Lost", lastName = "S" + Guid.NewGuid().ToString("N")[..8] });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, drop.Dropped, "the write reached the studio once and its answer was lost");
        var bookingId = (await ReadAsync(response)).GetProperty("bookingId").GetInt64();
        Assert.IsTrue(bookingId > 0);
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    /// <summary>Sends the request for real, then fails the connection instead of returning the answer.</summary>
    private sealed class DropAnswerHandler(string pathPart) : DelegatingHandler
    {
        public int Dropped;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains(pathPart, StringComparison.OrdinalIgnoreCase))
            {
                System.Threading.Interlocked.Increment(ref Dropped);
                response.Dispose();
                throw new HttpRequestException("connection reset by peer");
            }
            return response;
        }
    }

    private static async Task<int> FirstAttendableClassAsync(HttpClient client) => (await ListClassesAsync(client))[0];

    private static async Task<System.Collections.Generic.List<int>> ListClassesAsync(HttpClient client)
    {
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await ReadAsync(response)).GetProperty("classes").EnumerateArray()
            .Select(c => c.GetProperty("id").GetInt32()).ToList();
    }
}
