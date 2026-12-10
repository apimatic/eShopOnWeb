using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Studio endpoints. The Mindbody calls go through the real SDK client; only its HTTP transport is replaced, so a lost
/// connection after a write can be reproduced. The settings below are fixtures, not credentials.
/// </summary>
[TestClass]
public class StudioBookingTests
{
    private const string REGISTRATION =
        "\"homeLocationId\":1,\"firstName\":\"Demo\",\"lastName\":\"Shopper\",\"addressLine1\":\"1 Main St\",\"city\":\"Springfield\"," +
        "\"state\":\"CA\",\"postalCode\":\"93401\",\"dateOfBirth\":\"1990-05-17\",\"mobilePhone\":\"5551234567\",\"referredBy\":\"Google\"";

    private static WebApplicationFactory<Program> Factory(FakeMindbody mindbody, string? baseUrl = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mindbody:ApiKey", "test-key");
            builder.UseSetting("Mindbody:SiteId", "test-site");
            builder.UseSetting("Mindbody:Username", "test-user");
            builder.UseSetting("Mindbody:Password", "test-password");
            if (baseUrl is not null) builder.UseSetting("Mindbody:BaseUrl", baseUrl);
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(nameof(MindbodyPublicApi.MindbodyPublicApiClient))
                    .ConfigurePrimaryHttpMessageHandler(() => mindbody));
        });

    /// <summary>A new shopper per test: the in-memory identity store is shared by every factory in the process.</summary>
    private static async Task<HttpClient> ShopperAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var name = $"shopper-{Guid.NewGuid():N}@example.com";
        var created = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, AuthorizationConstants.DEFAULT_PASSWORD);
        Assert.IsTrue(created.Succeeded);
        var token = await scope.ServiceProvider.GetRequiredService<ITokenClaimsService>().GetTokenAsync(name);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task StudioRoutesNeedASignedInUserAndStaffRoutesNeedTheAdministratorRole()
    {
        await using var factory = Factory(new FakeMindbody());

        var anonymous = await factory.CreateClient().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var shopper = await (await ShopperAsync(factory)).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var shopperAdminBooking = await (await ShopperAsync(factory)).PostAsync("/api/studio/admin/class-bookings", Json("{\"shopper\":\"x\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, shopperAdminBooking.StatusCode);
    }

    [TestMethod]
    public async Task ABookingWhoseConnectionFailsIsSettledByReadingMindbodyAndANewRequestIsNotSentTwice()
    {
        var mindbody = new FakeMindbody { AddToClassFailsWithLostConnection = true, VisitExistsAfterBooking = true };
        await using var factory = Factory(mindbody);
        var client = await ShopperAsync(factory);

        var first = await client.PostAsync("/api/studio/class-bookings", Json("{\"classId\":5," + REGISTRATION + "}"));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var booking = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("booked", booking.GetProperty("status").GetString());

        // the app asks again because it saw no answer: it must see success, and Mindbody must not be asked to book again
        var retry = await client.PostAsync("/api/studio/class-bookings", Json("{\"classId\":5}"));
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        var again = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(booking.GetProperty("bookingId").GetString(), again.GetProperty("bookingId").GetString());
        Assert.AreEqual(1, mindbody.Count("addclienttoclass"));
        Assert.AreEqual(1, mindbody.Count("addclient"));
    }

    [TestMethod]
    public async Task ARefusedBookingIsReportedWithAReasonAndReleasesTheClaim()
    {
        var mindbody = new FakeMindbody { AddToClassRefusal = "Class is full." };
        await using var factory = Factory(mindbody);
        var client = await ShopperAsync(factory);

        var refused = await client.PostAsync("/api/studio/class-bookings", Json("{\"classId\":5," + REGISTRATION + "}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "Class is full.");

        // nothing was recorded as booked: a later request goes to Mindbody again
        mindbody.AddToClassRefusal = null;
        var retry = await client.PostAsync("/api/studio/class-bookings", Json("{\"classId\":5}"));
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
        Assert.AreEqual(2, mindbody.Count("addclienttoclass"));
    }

    [TestMethod]
    public async Task TheFirstBookingNeedsTheNewClientDetailsAndAnUnknownReferralIsRefused()
    {
        var mindbody = new FakeMindbody();
        await using var factory = Factory(mindbody);
        var client = await ShopperAsync(factory);

        var none = await client.PostAsync("/api/studio/class-bookings", Json("{\"classId\":5}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, none.StatusCode);
        StringAssert.Contains(await none.Content.ReadAsStringAsync(), "dateOfBirth");

        var badReferral = await client.PostAsync("/api/studio/class-bookings", Json("{\"classId\":5," + REGISTRATION.Replace("Google", "Nowhere") + "}"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, badReferral.StatusCode);
        Assert.AreEqual(0, mindbody.Count("addclient"));
    }

    [TestMethod]
    public async Task ClassTimesCarryTheStudiosOffsetWhateverOffsetTheSdkStamped()
    {
        var mindbody = new FakeMindbody();
        await using var factory = Factory(mindbody);

        var response = await (await ShopperAsync(factory)).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var list = await response.Content.ReadFromJsonAsync<JsonElement>();
        var start = list.GetProperty("classes")[0].GetProperty("startTime").GetString()!;
        Assert.IsTrue(start.EndsWith("-08:00") || start.EndsWith("-07:00"), start); // America/Los_Angeles
        Assert.IsTrue(start.Contains("T12:00:00"), start);
    }

    [TestMethod]
    public async Task TheBaseUrlSettingIsUsedVerbatimInsteadOfThePublicAddress()
    {
        var mindbody = new FakeMindbody();
        await using var factory = Factory(mindbody, "http://mindbody-override.test:8123");

        var response = await (await ShopperAsync(factory)).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.IsTrue(mindbody.Hosts.Count > 0);
        Assert.IsTrue(mindbody.Hosts.All(h => h == "mindbody-override.test:8123"), string.Join(",", mindbody.Hosts));
    }

    /// <summary>Answers the Mindbody paths the studio code uses.</summary>
    private sealed class FakeMindbody : HttpMessageHandler
    {
        private readonly List<string> _calls = new();
        public bool AddToClassFailsWithLostConnection { get; set; }
        public bool VisitExistsAfterBooking { get; set; }
        public string? AddToClassRefusal { get; set; }

        public List<string> Hosts { get; } = new();

        public int Count(string path) { lock (_calls) return _calls.Count(c => c.EndsWith("/" + path, StringComparison.OrdinalIgnoreCase)); }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.ToLowerInvariant();
            lock (_calls) { _calls.Add(path); Hosts.Add(request.RequestUri.Authority); }
            var start = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd") + "T12:00:00";
            var end = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd") + "T13:00:00";

            HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = Json(json), RequestMessage = request };

            if (path.EndsWith("/usertoken/issue")) return Task.FromResult(Ok("{\"AccessToken\":\"tok\",\"TokenType\":\"Bearer\",\"Expires\":\"2099-01-01T00:00:00Z\"}"));
            if (path.EndsWith("/site/sites")) return Task.FromResult(Ok("{\"Sites\":[{\"TimeZone\":\"America/Los_Angeles\"}]}"));
            if (path.EndsWith("/site/locations")) return Task.FromResult(Ok("{\"PaginationResponse\":{\"PageSize\":1,\"TotalResults\":1},\"Locations\":[{\"Id\":1,\"Name\":\"Main\"}]}"));
            if (path.EndsWith("/client/clientreferraltypes")) return Task.FromResult(Ok("{\"ReferralTypes\":[\"Google\"]}"));
            if (path.EndsWith("/client/requiredclientfields")) return Task.FromResult(Ok("{\"RequiredClientFields\":[\"BirthDate\"]}"));
            if (path.EndsWith("/client/addclient")) return Task.FromResult(Ok("{\"Client\":{\"Id\":\"c1\"},\"Status\":\"Success\"}"));
            if (path.EndsWith("/client/clients")) return Task.FromResult(Ok("{\"PaginationResponse\":{\"PageSize\":0,\"TotalResults\":0},\"Clients\":[]}"));
            if (path.EndsWith("/class/classes"))
                return Task.FromResult(Ok("{\"PaginationResponse\":{\"PageSize\":1,\"TotalResults\":1},\"Classes\":[{\"Id\":5,\"Active\":true,\"IsCanceled\":false,\"IsAvailable\":true," +
                                          "\"MaxCapacity\":10,\"TotalBooked\":0,\"StartDateTime\":\"" + start + "\",\"EndDateTime\":\"" + end + "\",\"ClassDescription\":{\"Name\":\"Yoga\"}}]}"));
            if (path.EndsWith("/class/addclienttoclass"))
            {
                if (AddToClassFailsWithLostConnection) throw new HttpRequestException("connection reset");
                if (AddToClassRefusal is not null)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = Json("{\"Error\":{\"Message\":\"" + AddToClassRefusal + "\",\"Code\":\"InvalidClassState\"}}"),
                        RequestMessage = request
                    });
                return Task.FromResult(Ok("{\"Visit\":{\"Id\":77,\"ClassId\":5,\"ClientId\":\"c1\"}}"));
            }
            if (path.EndsWith("/client/clientschedule"))
                return Task.FromResult(Ok(VisitExistsAfterBooking
                    ? "{\"PaginationResponse\":{\"PageSize\":1,\"TotalResults\":1},\"Visits\":[{\"Id\":77,\"ClassId\":5,\"ClientId\":\"c1\"}]}"
                    : "{\"PaginationResponse\":{\"PageSize\":0,\"TotalResults\":0},\"Visits\":[]}"));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Json("{}"), RequestMessage = request });
        }
    }
}
