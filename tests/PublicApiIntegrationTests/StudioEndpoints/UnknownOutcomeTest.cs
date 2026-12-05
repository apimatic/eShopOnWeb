using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The real Mindbody sandbox, with the connection cut after the request has been sent: the write may have landed, so the app
/// must settle the outcome by re-reading Mindbody instead of reporting a failure (and must not book twice).
/// </summary>
[TestClass]
public class UnknownOutcomeTest
{
    /// <summary>Forwards the call to Mindbody, then fails the connection for the paths it was told to cut.</summary>
    private sealed class CutAfterSend : DelegatingHandler
    {
        private readonly string _pathPart;
        private int _cuts;
        public int Cuts => _cuts;

        public CutAfterSend(string pathPart) => _pathPart = pathPart;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri!.AbsolutePath.Contains(_pathPart, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref _cuts) == 1)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return response;
        }
    }

    [TestMethod]
    public async Task ABookingWhoseConnectionDropsAfterSendingIsSettledNotFailed()
    {
        var cut = new CutAfterSend("addclienttoclass");
        await using var factory = ProgramTest.NewFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Configure<HttpClientFactoryOptions>("MindbodyPublicApiClient",
                o => o.HttpMessageHandlerBuilderActions.Add(b => b.AdditionalHandlers.Add(cut)))));

        HttpClient Shopper()
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
            return client;
        }

        var list = await Shopper().GetFromJsonAsync<JsonElement>("api/studio/classes");
        var open = list.GetProperty("items").EnumerateArray()
            .Where(c => !c.GetProperty("isFull").GetBoolean()
                        && DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!) > DateTimeOffset.UtcNow.AddHours(2))
            .ToList();
        var classId = open[0].GetProperty("id").GetInt32();
        var unique = Guid.NewGuid().ToString("N")[..8];
        var request = new
        {
            classId, firstName = "Cut" + unique, lastName = "Shopper", email = $"cut{unique}@example.com", homeLocationId = 1,
            addressLine1 = "1 Test Street", city = "Austin", state = "TX", postalCode = "78701", birthDate = "1990-04-05",
            mobilePhone = "5125550101", referral = "Google",
        };

        var first = await Shopper().PostAsJsonAsync("api/studio/class-bookings", request);
        Assert.IsTrue(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        Assert.AreEqual(1, cut.Cuts, "the connection really was cut after the write was sent");
        var bookingId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetString();

        // asking again returns the same booking (nothing was booked twice)
        var again = await Shopper().PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetString());

        Assert.AreEqual(HttpStatusCode.NoContent, (await Shopper().DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }
}
