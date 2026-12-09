using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox: its credentials come from the <c>Mindbody:</c> configuration section
/// (user-secrets in development). Nothing about Mindbody is stubbed; the only fault injection is at the HttpClient seam.
/// </summary>
[TestClass]
public class StudioEndpointsTests
{
    private static HttpClient Client(string token, WebApplicationFactory<Program>? factory = null)
    {
        var c = (factory ?? new WebApplicationFactory<Program>()).CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetProperty("items").GetArrayLength() > 0);
        Assert.IsFalse(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayPlusSevenDaysAndCarryUtcOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.IsTrue(items.Count > 0);
        foreach (var item in items)
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = item.GetProperty(name).GetString()!;
                // ISO-8601 date-time with an explicit offset (the sandbox studio is in America/Los_Angeles)
                StringAssert.Matches(text, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d([+-]\d\d:\d\d|Z)$"));
                Assert.IsTrue(text.EndsWith("-08:00") || text.EndsWith("-07:00"), text);
            }
            Assert.IsTrue(DateTimeOffset.Parse(item.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(item.GetProperty("startTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task SlotsCoverAnyRangeAndHonourDaylightSavingOffsets()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        // 2027-03-14 is the spring-forward day in America/Los_Angeles: 02:00-03:00 does not exist
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var starts = doc.RootElement.EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(starts.Any(s => s.StartsWith("2027-03-13") && s.EndsWith("-08:00")));
        Assert.IsTrue(starts.Any(s => s.StartsWith("2027-03-14") && s.EndsWith("-07:00")));
        Assert.IsFalse(starts.Any(s => s.StartsWith("2027-03-14T02:")));
    }

    [TestMethod]
    public async Task SlotsRejectBadInput()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2026-12-12&to=2026-12-10")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=200")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=4&from=2026-12-10&to=2026-12-10")).StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingWithoutClientDetailsIsRefusedWithAReason()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "client_details_required");
    }

    /// <summary>
    /// The connection fails after the studio has already booked the shopper. The request must come back as the
    /// success it is, and the retry the mobile app sends must get the same booking.
    /// </summary>
    [TestMethod]
    public async Task ABookingWhoseConnectionFailsAfterTheStudioActedIsSettledAsBooked()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new DropAnswerHandler("/class/addclienttoclass"))));
        var client = Client(ApiTokenHelper.GetNormalUserToken(), factory);

        var classId = await FindOpenClassId(client);
        var body = new
        {
            classId,
            client = new
            {
                firstName = "Demo", lastName = "Shopper", homeLocationId = 1, streetAddress = "1 Main St", city = "San Luis Obispo",
                state = "CA", postalCode = "93401", dateOfBirth = "1990-05-01", mobileNumber = "8055550123", howHeard = "Google",
            },
        };
        var first = await client.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var firstText = await first.Content.ReadAsStringAsync();
        var retry = await client.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
        Assert.AreEqual(firstText, await retry.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(firstText);
        var id = doc.RootElement.GetProperty("bookingId").GetInt64();
        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{id}");
        Assert.AreEqual(HttpStatusCode.NoContent, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        // a booking that is not the caller's own is not found
        var other = await Client(ApiTokenHelper.GetAdminUserToken(), factory).DeleteAsync($"api/studio/class-bookings/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode);
    }

    private static async Task<int> FindOpenClassId(HttpClient client)
    {
        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await client.GetAsync($"api/studio/classes?from={from}&to={from}");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("spotsLeft").GetInt32() > 3).GetProperty("id").GetInt32();
    }

    /// <summary>Sends the request to the real studio, then fails the connection instead of returning its answer.</summary>
    private sealed class DropAnswerHandler : DelegatingHandler
    {
        private readonly string _path;
        private int _dropped;

        public DropAnswerHandler(string path) : base(new SocketsHttpHandler()) => _path = path;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.EndsWith(_path, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref _dropped) == 1)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the studio acted");
            }
            return response;
        }
    }
}
