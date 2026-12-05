using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The connection fails after Mindbody has already acted: the write lands, the answer is lost. The real
/// sandbox is still used; only the transport is made to drop the answer of the named write.
/// </summary>
[TestClass]
public class StudioLostAnswerTests
{
    /// <summary>Sends the request for real, then drops the answer of the writes whose path ends with one of the given paths.</summary>
    private sealed class LosesAnswerHandler : DelegatingHandler
    {
        private readonly string[] _paths;
        public int Dropped;

        public LosesAnswerHandler(params string[] paths) : base(new SocketsHttpHandler()) => _paths = paths;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Post && _paths.Any(p => request.RequestUri!.AbsolutePath.EndsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                response.Dispose();
                Interlocked.Increment(ref Dropped);
                throw new HttpRequestException("connection reset after the request was sent");
            }

            return response;
        }
    }

    private const string Details =
        "\"homeLocationId\":1,\"firstName\":\"Lost\",\"lastName\":\"Answer\",\"streetAddress\":\"1 Main St\"," +
        "\"city\":\"Austin\",\"state\":\"TX\",\"postalCode\":\"78701\",\"dateOfBirth\":\"1991-06-02\"," +
        "\"mobilePhone\":\"5125550188\",\"referredBy\":\"Google\"";

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ABookingWhoseAnswerIsLostIsSettledByLookingItUp_AndSoIsItsCancellation()
    {
        _ = ProgramTest.NewClient; // maps the settings and starts the default host once
        var handler = new LosesAnswerHandler("/class/addclienttoclass", "/class/removeclientfromclass", "/client/addclient");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler)));

        var name = $"studio-lost-{Guid.NewGuid():N}@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var created = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(created.Succeeded);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetToken(name));

        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd");
        var list = JsonDocument.Parse(await client.GetStringAsync($"api/studio/classes?from={from}&to={to}")).RootElement;
        var classId = list.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("maxCapacity").ValueKind == JsonValueKind.Number &&
                        c.GetProperty("totalBooked").GetInt32() + 1 < c.GetProperty("maxCapacity").GetInt32())
            .GetProperty("id").GetInt32();

        // the client is created at the studio but the answer is lost: the profile is found again, not duplicated
        var booked = await client.PostAsync("api/studio/class-bookings", Body($"{{\"classId\":{classId},{Details}}}"));
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        Assert.IsTrue(handler.Dropped >= 2, "both the client creation and the booking lost their answers");
        var bookingId = JsonDocument.Parse(await booked.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetGuid();

        var again = await client.PostAsync("api/studio/class-bookings", Body($"{{\"classId\":{classId}}}"));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(bookingId, JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetGuid());

        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("cancelled", JsonDocument.Parse(await cancel.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
    }
}
