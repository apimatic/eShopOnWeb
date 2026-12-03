using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// A write whose connection fails after Mindbody acted. The handler forwards the request to the real sandbox and
/// then drops the response, so the outcome is genuinely unknown to the app.
/// </summary>
[TestClass]
public class StudioUnknownOutcomeTest
{
    private sealed class DropResponseHandler : DelegatingHandler
    {
        private readonly string _pathPart;
        public int Dropped;
        public DropResponseHandler(string pathPart) => _pathPart = pathPart;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);   // Mindbody has acted
            if (request.RequestUri!.AbsolutePath.Contains(_pathPart, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref Dropped);
                response.Dispose();
                throw new HttpRequestException("connection reset");
            }
            return response;
        }
    }

    private const string Profile =
        """{"addressLine1":"1 Test St","city":"San Luis Obispo","state":"CA","postalCode":"93401","birthDate":"1990-05-01","mobilePhone":"8055551234","referredBy":"Google","homeLocationId":1}""";

    [TestMethod]
    public async Task ABookingWhoseResponseIsLostIsSettledByReReadingTheSchedule_NotReportedAsAFailure()
    {
        var handler = new DropResponseHandler("addclienttoclass");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .AddHttpMessageHandler(() => handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var today = DateTime.UtcNow.Date;
        var list = JsonDocument.Parse(await client.GetStringAsync(
            $"api/studio/classes?from={today.AddDays(3):yyyy-MM-dd}&to={today.AddDays(6):yyyy-MM-dd}")).RootElement;
        var classId = list.GetProperty("classes").EnumerateArray().Last(c => c.GetProperty("spotsLeft").GetInt32() > 2).GetProperty("id").GetInt32();

        var response = await client.PostAsync("api/studio/class-bookings",
            new StringContent($$"""{"classId":{{classId}},"profile":{{Profile}}}""", System.Text.Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(1, handler.Dropped, "the write was sent once and never resent by the SDK");
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, text);
        var bookingId = JsonDocument.Parse(text).RootElement.GetProperty("bookingId").GetString();

        // the same request again is answered with the same booking, and Mindbody is not asked to book a second time
        var again = await client.PostAsync("api/studio/class-bookings",
            new StringContent($$"""{"classId":{{classId}}}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreEqual(bookingId, JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetString());
        Assert.AreEqual(1, handler.Dropped);

        await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");   // clean up the sandbox
    }
}
