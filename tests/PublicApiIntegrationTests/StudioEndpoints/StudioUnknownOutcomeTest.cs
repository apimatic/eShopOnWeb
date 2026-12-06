using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Fails the connection AFTER the studio (Mindbody sandbox) has carried out the write: the request really goes through,
/// then the caller's connection drops. The endpoint must settle the outcome by re-reading, not report a failure.
/// </summary>
[TestClass]
public class StudioUnknownOutcomeTest
{
    private sealed class DropAfterSendHandler : DelegatingHandler
    {
        private readonly string _pathEnd;
        public int Dropped;

        public DropAfterSendHandler(string pathEnd, HttpMessageHandler inner) : base(inner) => _pathEnd = pathEnd;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.RequestUri!.AbsolutePath.EndsWith(_pathEnd, StringComparison.OrdinalIgnoreCase) && Interlocked.Exchange(ref Dropped, 1) == 0)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the studio acted");
            }

            return response;
        }
    }

    [TestMethod]
    public async Task ABookingWhoseConnectionDropsAfterTheStudioActedIsAnsweredWithTheBooking()
    {
        var handler = new DropAfterSendHandler("/class/addclienttoclass", new SocketsHttpHandler());
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        // A class on a coming day that shoppers can attend.
        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        using var list = JsonDocument.Parse(await client.GetStringAsync($"/api/studio/classes?from={from}&to={from}"));
        var classId = list.RootElement.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("spotsLeft").GetInt32() > 0).GetProperty("id").GetInt32();

        var details = new
        {
            classId,
            homeLocationId = 2,
            addressLine1 = "1 Main St",
            city = "San Luis Obispo",
            state = "CA",
            postalCode = "93401",
            birthDate = "1990-05-17",
            mobilePhone = "8055550123",
            referredBy = "Google",
        };
        var response = await client.PostAsJsonAsync("/api/studio/class-bookings", details);
        var body = await response.Content.ReadAsStringAsync();
        try
        {
            Assert.AreEqual(1, handler.Dropped, "the connection was meant to drop once");
            Assert.IsTrue(response.IsSuccessStatusCode, body);
            using var doc = JsonDocument.Parse(body);
            Assert.AreEqual(classId, doc.RootElement.GetProperty("classId").GetInt32());
            Assert.IsTrue(doc.RootElement.GetProperty("bookingId").GetInt64() > 0);
        }
        finally
        {
            if (response.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                await client.DeleteAsync($"/api/studio/class-bookings/{doc.RootElement.GetProperty("bookingId").GetInt64()}");
            }
        }
    }
}
