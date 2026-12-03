using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox (credentials from the MINDBODY_* environment variables).
/// Nothing in Mindbody is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly object Profile = new
    {
        homeLocationId = 1,
        streetAddress = "1 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055551234",
        referredBy = "Google",
    };

    private static HttpClient Client(WebApplicationFactory<Program>? factory, string token)
    {
        var client = (factory ?? ProgramTest.Create()).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(null, ApiTokenHelper.GetNormalUserToken());

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static void AssertIsoWithOffset(string text) =>
        Assert.IsTrue(DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:sszzz", null, System.Globalization.DateTimeStyles.None, out _),
            $"'{text}' is not an ISO-8601 date-time with its UTC offset");

    private static StringContent AsJson(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ClassesAreListedForTheDefaultWindowWithOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var classes = (await Json(response)).GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            AssertIsoWithOffset(c.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(c.GetProperty("endTime").GetString()!);
            Assert.IsFalse(c.TryGetProperty("clients", out _), "rosters are staff-only");
        }
    }

    [TestMethod]
    public async Task SlotsAreListedForEachDayWithOffsets()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=200&from=2026-12-07&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await Json(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.AreEqual(2, slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count());
        foreach (var s in slots) AssertIsoWithOffset(s.GetProperty("endTime").GetString()!);
    }

    [TestMethod]
    public async Task SlotsRefuseAnUnknownSessionType()
    {
        var response = await Shopper().GetAsync("api/studio/slots?sessionTypeId=999999&from=2026-12-07&to=2026-12-08");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        var admin = await Client(null, ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        Assert.IsTrue((await Json(admin)).GetProperty("trainers").GetArrayLength() > 0);
    }

    private static async Task<int> FindBookableClass(HttpClient client)
    {
        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd");
        var list = await Json(await client.GetAsync($"api/studio/classes?from={from}&to={to}"));
        return list.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2)
            .GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task ABookingSentTwiceAtOnceIsOneBookingAndCancelsCleanly()
    {
        var factory = ProgramTest.Create();
        var client = Client(factory, ApiTokenHelper.GetNormalUserToken());
        var classId = await FindBookableClass(client);

        var both = await Task.WhenAll(
            client.PostAsync("api/studio/class-bookings", AsJson(new { classId, profile = Profile })),
            client.PostAsync("api/studio/class-bookings", AsJson(new { classId, profile = Profile })));
        Assert.IsTrue(both.All(r => r.StatusCode == HttpStatusCode.OK), "a request sent again must be answered with a success");
        var ids = await Task.WhenAll(both.Select(async r => (await Json(r)).GetProperty("bookingId").GetInt64()));
        Assert.AreEqual(ids[0], ids[1]);
        AssertIsoWithOffset((await Json(both[0])).GetProperty("startTime").GetString()!);

        var stranger = Client(factory, ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"api/studio/class-bookings/{ids[0]}")).StatusCode);

        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{ids[0]}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{ids[0]}")).StatusCode);
    }

    [TestMethod]
    public async Task AdminCanBookAShopperButAShopperCannot()
    {
        var factory = ProgramTest.Create();
        var shopper = Client(factory, ApiTokenHelper.GetNormalUserToken());
        var admin = Client(factory, ApiTokenHelper.GetAdminUserToken());
        var classId = await FindBookableClass(shopper);

        var forbidden = await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "demouser@microsoft.com", classId });
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var booked = await admin.PostAsync("api/studio/admin/class-bookings",
            AsJson(new { shopper = "demouser@microsoft.com", classId, profile = Profile }));
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode);
        var id = (await Json(booked)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }

    /// <summary>Forwards each request to the real sandbox, then drops the connection on the first booking POST.</summary>
    private sealed class DropAfterBookingHandler : DelegatingHandler
    {
        public int Dropped;
        public DropAfterBookingHandler() : base(new SocketsHttpHandler()) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.EndsWith("/class/addclienttoclass", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref Dropped) == 1)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset (test)");
            }
            return response;
        }
    }

    [TestMethod]
    public async Task ABookingWhoseConnectionDropsAfterTheStudioActedIsSettledNotReportedAsAFailure()
    {
        var handler = new DropAfterBookingHandler();
        var factory = ProgramTest.Create(b => b.ConfigureServices(s =>
            s.AddHttpClient(nameof(MindbodyPublicApi.MindbodyPublicApiClient)).ConfigurePrimaryHttpMessageHandler(() => handler)));
        var client = Client(factory, ApiTokenHelper.GetNormalUserToken());
        var classId = await FindBookableClass(client);

        var response = await client.PostAsync("api/studio/class-bookings", AsJson(new { classId, profile = Profile }));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, handler.Dropped);
        var id = (await Json(response)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }
}
