using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// A write that reaches the real Mindbody sandbox and whose answer is then lost (the connection drops after the
/// request was sent): the studio did act, so the endpoint must settle the outcome from the studio, not report a failure.
/// </summary>
[TestClass]
public class UnknownOutcomeTest
{
    private sealed class DropAnswerAfterSend : DelegatingHandler
    {
        public static volatile string? PathToDrop;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct); // the real call is made and lands
            var drop = PathToDrop;
            if (drop != null && request.RequestUri!.AbsolutePath.Contains(drop, StringComparison.OrdinalIgnoreCase))
            {
                PathToDrop = null;
                response.Dispose();
                throw new HttpRequestException("the connection dropped after the request was sent");
            }
            return response;
        }
    }

    [TestMethod]
    public async Task ABookingAndACancellationWhoseAnswerWasLostAreSettledFromTheStudio()
    {
        using var factory = ProgramTest.Create(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient("Mindbody").AddHttpMessageHandler(() => new DropAnswerAfterSend())));
        var shopper = factory.CreateClient();
        shopper.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-dd");
        var listed = JsonDocument.Parse(await shopper.GetStringAsync($"api/studio/classes?from={from}&to={to}")).RootElement.EnumerateArray().ToList();
        var candidate = listed.Last(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Number && c.GetProperty("spotsLeft").GetInt32() > 2);
        var body = new
        {
            classId = candidate.GetProperty("id").GetInt32(),
            homeLocationId = 1, addressLine1 = "870 Broad St", city = "San Luis Obispo", state = "CA", postalCode = "93401",
            birthDate = "1990-05-17", mobilePhone = "8055551234", referredBy = "Google",
        };

        DropAnswerAfterSend.PathToDrop = "addclienttoclass";
        var booked = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.IsTrue(booked.IsSuccessStatusCode, "the booking landed, so it is a success: " + await booked.Content.ReadAsStringAsync());
        var id = JsonDocument.Parse(await booked.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetInt64();
        Assert.IsTrue(id > 0);

        DropAnswerAfterSend.PathToDrop = "removeclientfromclass";
        var cancelled = await shopper.DeleteAsync($"api/studio/class-bookings/{id}");
        Assert.AreEqual(HttpStatusCode.NoContent, cancelled.StatusCode);

        // and it really is gone at the studio: booking again makes a new booking
        var rebooked = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.IsTrue(rebooked.IsSuccessStatusCode);
        var newId = JsonDocument.Parse(await rebooked.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetInt64();
        Assert.AreNotEqual(id, newId);
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{newId}")).StatusCode);
    }
}
