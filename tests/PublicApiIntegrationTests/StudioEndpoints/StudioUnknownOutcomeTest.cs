using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The connection drops AFTER Mindbody has booked the class (the real sandbox call is made, its answer is lost).
/// The booking must still end as one 201, never as a failure and never as a second booking.
/// </summary>
[TestClass]
public class StudioUnknownOutcomeTest
{
    private sealed class DropAfterBookingHandler : DelegatingHandler
    {
        public int Drops;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/class/addclienttoclass", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref Drops) == 1)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the write was sent");
            }
            return response;
        }
    }

    [TestMethod]
    public async Task ABookingWhoseAnswerIsLostIsSettledAndReturnedAsSuccess()
    {
        var handler = new DropAfterBookingHandler();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName).AddHttpMessageHandler(() => handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            ApiTokenHelper.CreateUserToken($"studio-test-{Guid.NewGuid():N}@example.com"));

        var classes = JsonDocument.Parse(await client.GetStringAsync("api/studio/classes")).RootElement.GetProperty("classes");
        var classId = classes.EnumerateArray().First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2)
            .GetProperty("classId").GetInt32();
        var body = new
        {
            classId, homeLocationId = 1, streetAddress = "870 Broad St", city = "San Luis Obispo", state = "CA",
            postalCode = "93401", dateOfBirth = "1990-05-17", mobilePhone = "8055550123", referredBy = "Google",
        };

        var response = await client.PostAsync("api/studio/class-bookings", new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, text);
        Assert.AreEqual(1, handler.Drops, "the connection was dropped once, after the write was sent");
        var id = JsonDocument.Parse(text).RootElement.GetProperty("bookingId").GetString();

        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }
}
