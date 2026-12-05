using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox through the app (credentials come from the Mindbody:
/// configuration section, i.e. user-secrets). Nothing is stubbed. Each run creates its own shopper
/// identity so the sandbox client is created fresh.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private const string ClassesPath = "/api/studio/classes";

    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<string> NewShopper()
    {
        var name = $"studio-test-{Guid.NewGuid():N}@example.com";
        using var scope = ProgramTest.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var result = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, "Pass@word1");
        Assert.IsTrue(result.Succeeded, string.Join(",", result.Errors.Select(e => e.Description)));
        return name;
    }

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static object Details(object? extra = null) => new
    {
        homeLocationId = 1,
        firstName = "Studio",
        lastName = "Tester" + Guid.NewGuid().ToString("N")[..6],
        addressLine1 = "1 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055550123",
        referredBy = "Google",
    };

    private static async Task<JsonDocument> Body(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync());

    private static void AssertIsoWithOffset(string value)
    {
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(value, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)$"), value);
    }

    [TestMethod]
    public async Task ClassesNeedASignedInUser()
    {
        var response = await ProgramTest.NewClient.GetAsync(ClassesPath);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var client = As(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync(ClassesPath);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = await Body(response);
        var classes = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox has classes in the next week");
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            AssertIsoWithOffset(start);
            AssertIsoWithOffset(end);
            Assert.IsTrue(DateTimeOffset.Parse(start) < DateTimeOffset.Parse(end));
        }
    }

    [TestMethod]
    public async Task RejectsABackwardsRange()
    {
        var client = As(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync($"{ClassesPath}?from=2026-12-10&to=2026-12-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var bad = await client.GetAsync($"{ClassesPath}?from=soon");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [TestMethod]
    public async Task ListsSessionTimesForEachDay()
    {
        var client = As(ApiTokenHelper.GetNormalUserToken());
        var from = DateTime.UtcNow.Date.AddDays(3);
        var to = from.AddDays(1);
        var response = await client.GetAsync($"/api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = await Body(response);
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        Assert.AreEqual(2, days.Count);
        foreach (var s in slots)
        {
            AssertIsoWithOffset(s.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(s.GetProperty("endTime").GetString()!);
        }
    }

    [TestMethod]
    public async Task SlotsRefuseASessionTypeThatIsNotOneToOne()
    {
        var client = As(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("/api/studio/slots?sessionTypeId=4&from=2026-12-07&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var asShopper = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, asShopper.StatusCode);

        var asAdmin = await As(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, asAdmin.StatusCode, await asAdmin.Content.ReadAsStringAsync());
        using var doc = await Body(asAdmin);
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
    }

    private static async Task<int> FindClassWithRoom(HttpClient client, int skip = 0)
    {
        var response = await client.GetAsync($"{ClassesPath}?from={DateTime.UtcNow.AddDays(2):yyyy-MM-dd}&to={DateTime.UtcNow.AddDays(5):yyyy-MM-dd}");
        using var doc = await Body(response);
        return doc.RootElement.GetProperty("classes").EnumerateArray()
            .Where(c => c.GetProperty("spotsLeft").ValueKind != JsonValueKind.Number || c.GetProperty("spotsLeft").GetInt32() > 3)
            .Skip(skip).First().GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task ClassBookingLifecycle()
    {
        var shopper = await NewShopper();
        var client = As(ApiTokenHelper.GetUserToken(shopper));
        var classId = await FindClassWithRoom(client);

        // The first booking must carry the new-client details.
        var bare = await client.PostAsync("/api/studio/class-bookings", Json(new { classId }));
        Assert.AreEqual(HttpStatusCode.BadRequest, bare.StatusCode);

        var details = Details();
        var json = JsonSerializer.Serialize(details);
        var merged = JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, object>>(json)!;
        merged["classId"] = classId;

        // Two identical requests at once (the app resends): one booking.
        var both = await Task.WhenAll(
            client.PostAsync("/api/studio/class-bookings", Json(merged)),
            client.PostAsync("/api/studio/class-bookings", Json(merged)));
        var ids = new System.Collections.Generic.List<long>();
        foreach (var r in both)
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
            using var d = await Body(r);
            ids.Add(d.RootElement.GetProperty("bookingId").GetInt64());
        }
        Assert.AreEqual(ids[0], ids[1]);

        // A later resend, without the details, gets the same booking.
        var again = await client.PostAsync("/api/studio/class-bookings", Json(new { classId }));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        using (var d = await Body(again)) Assert.AreEqual(ids[0], d.RootElement.GetProperty("bookingId").GetInt64());

        // Someone else cannot cancel it.
        var other = await NewShopper();
        var stranger = await As(ApiTokenHelper.GetUserToken(other)).DeleteAsync($"/api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);

        // The owner cancels; a resend of the cancel is a success too.
        var cancel = await client.DeleteAsync($"/api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await client.DeleteAsync($"/api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode, await cancelAgain.Content.ReadAsStringAsync());

        // The front desk can place the same shopper in a class, and the shopper can cancel that.
        var adminBook = await As(ApiTokenHelper.GetAdminUserToken())
            .PostAsync("/api/studio/admin/class-bookings", Json(new { shopper, classId }));
        Assert.AreEqual(HttpStatusCode.OK, adminBook.StatusCode, await adminBook.Content.ReadAsStringAsync());
        using var ab = await Body(adminBook);
        var adminBookingId = ab.RootElement.GetProperty("bookingId").GetInt64();
        var cancel2 = await client.DeleteAsync($"/api/studio/class-bookings/{adminBookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel2.StatusCode, await cancel2.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsAndNeedsKnownShopperAndClass()
    {
        var asShopper = await As(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("/api/studio/admin/class-bookings", Json(new { shopper = "x", classId = 1 }));
        Assert.AreEqual(HttpStatusCode.Forbidden, asShopper.StatusCode);

        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var noShopper = await admin.PostAsync("/api/studio/admin/class-bookings", Json(new { classId = 1 }));
        Assert.AreEqual(HttpStatusCode.BadRequest, noShopper.StatusCode);
        var unknown = await admin.PostAsync("/api/studio/admin/class-bookings", Json(new { shopper = "nobody@example.com", classId = 1 }));
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [TestMethod]
    public async Task AppointmentBookingLifecycle()
    {
        var shopper = await NewShopper();
        var client = As(ApiTokenHelper.GetUserToken(shopper));

        // A start time from the session times list, a few days out.
        var day = DateTime.UtcNow.Date.AddDays(4);
        var slotsResponse = await client.GetAsync($"/api/studio/slots?sessionTypeId=200&from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");
        using var slotsDoc = await Body(slotsResponse);
        var start = slotsDoc.RootElement.GetProperty("slots").EnumerateArray()
            .Select(s => s.GetProperty("startTime").GetString()!)
            .First(s => s.Contains("T10:00:00"));

        var merged = JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, object>>(JsonSerializer.Serialize(Details()))!;
        merged["sessionTypeId"] = 200;
        merged["locationId"] = 1;
        merged["startTime"] = start;

        var first = await client.PostAsync("/api/studio/appointment-bookings", Json(merged));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        using var f = await Body(first);
        var bookingId = f.RootElement.GetProperty("bookingId").GetInt64();
        AssertIsoWithOffset(f.RootElement.GetProperty("startTime").GetString()!);
        Assert.AreEqual(DateTimeOffset.Parse(start), DateTimeOffset.Parse(f.RootElement.GetProperty("startTime").GetString()!));

        var second = await client.PostAsync("/api/studio/appointment-bookings", Json(merged));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode, await second.Content.ReadAsStringAsync());
        using var s2 = await Body(second);
        Assert.AreEqual(bookingId, s2.RootElement.GetProperty("bookingId").GetInt64());

        var stranger = await As(ApiTokenHelper.GetUserToken(await NewShopper())).DeleteAsync($"/api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.NotFound, stranger.StatusCode);

        var cancel = await client.DeleteAsync($"/api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await client.DeleteAsync($"/api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode, await cancelAgain.Content.ReadAsStringAsync());
    }

    /// <summary>Lets a request reach the studio, then fails the connection before the answer is read.</summary>
    private sealed class DropAnswerHandler : DelegatingHandler
    {
        private readonly string _pathPart;
        public int Sends;

        public DropAnswerHandler(string pathPart) => _pathPart = pathPart;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains(_pathPart, StringComparison.OrdinalIgnoreCase))
            {
                System.Threading.Interlocked.Increment(ref Sends);
                response.Dispose();
                throw new HttpRequestException("connection reset after the studio acted");
            }
            return response;
        }
    }

    /// <summary>
    /// The booking reaches the studio but the connection fails before the answer: the app settles the
    /// outcome itself by reading the client's visits, sends the write once, and answers with the booking.
    /// </summary>
    [TestMethod]
    public async Task ABookingWhoseAnswerIsLostIsSettledFromTheStudio()
    {
        var drop = new DropAnswerHandler("addclienttoclass");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(services =>
                services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                    .AddHttpMessageHandler(() => drop)));

        var name = $"studio-test-{Guid.NewGuid():N}@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.IsTrue((await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, "Pass@word1")).Succeeded);
        }
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(name));
        var classId = await FindClassWithRoom(client, 1);

        var merged = JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, object>>(JsonSerializer.Serialize(Details()))!;
        merged["classId"] = classId;
        var response = await client.PostAsync("/api/studio/class-bookings", Json(merged));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, drop.Sends, "the write is sent exactly once");
        using var doc = await Body(response);
        var bookingId = doc.RootElement.GetProperty("bookingId").GetInt64();

        // clean up
        var cancel = await client.DeleteAsync($"/api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
    }
}
