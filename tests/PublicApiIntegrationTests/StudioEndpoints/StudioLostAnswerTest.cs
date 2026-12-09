using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The connection fails after Mindbody has acted: the request really reaches the sandbox, but its answer is lost on the way back.
/// The booking must still be answered with a success (the app settles the outcome by re-reading the studio schedule).
/// </summary>
[TestClass]
public class StudioLostAnswerTest
{
    /// <summary>Lets the call through to the real studio, then drops the answer once.</summary>
    private sealed class DropAnswerOnce : DelegatingHandler
    {
        private readonly string _pathPart;
        private int _dropped;
        public int Dropped => _dropped;

        public DropAnswerOnce(string pathPart) => _pathPart = pathPart;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.RequestUri!.AbsolutePath.Contains(_pathPart, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref _dropped, 1) == 0)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the studio acted");
            }

            return response;
        }
    }

    [TestMethod]
    public async Task ClassBookingWhoseAnswerIsLostIsStillAnsweredWithSuccess()
    {
        var dropper = new DropAnswerOnce("addclienttoclass");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddHttpClient("MindbodyPublicApiClient").AddHttpMessageHandler(() => dropper)));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var classes = JsonDocument.Parse(await client.GetStringAsync("api/studio/classes")).RootElement;
        var candidate = classes.GetProperty("classes").EnumerateArray().FirstOrDefault(c => c.GetProperty("spotsLeft").GetInt32() > 1);
        if (candidate.ValueKind == JsonValueKind.Undefined)
            Assert.Inconclusive("The sandbox has no bookable class in the next week.");
        var classId = candidate.GetProperty("id").GetInt32();

        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new
        {
            classId,
            profile = new
            {
                homeLocationId = 1, addressLine1 = "1 Main St", city = "San Luis Obispo", state = "CA", postalCode = "93401",
                birthDate = "1990-05-01", mobilePhone = "8055550123", referredBy = "Google",
            },
        });

        Assert.AreEqual(1, dropper.Dropped, "the answer of the booking call should have been dropped");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var bookingId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(bookingId));

        // Leave the sandbox as it was.
        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
    }
}
