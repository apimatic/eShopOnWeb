using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Everything goes to the real sandbox. Only the connection is made to fail: a write's request is dropped on the
/// way out, as a lost connection would, so no Mindbody answer is invented.
/// </summary>
[TestClass]
public class StudioConnectionFailureTest
{
    private sealed class DropWritesHandler : DelegatingHandler
    {
        public volatile bool Drop = true;
        public int Dropped;

        public DropWritesHandler() : base(new HttpClientHandler()) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Drop && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/class/addclienttoclass", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref Dropped);
                throw new HttpRequestException("connection reset");
            }
            return base.SendAsync(request, ct);
        }
    }

    [TestMethod]
    public async Task ABookingWhoseConnectionFailsIsSettledNotLeftHalfDone()
    {
        var handler = new DropWritesHandler();
        using var app = StudioEndpointsTest.NewIsolatedApp(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler));
        var shopper = StudioEndpointsTest.ClientFor(app, ApiTokenHelper.GetNormalUserToken());

        var classes = (await StudioEndpointsTest.JsonOf(await shopper.GetAsync("api/studio/classes"))).GetProperty("classes").EnumerateArray().ToList();
        var classId = classes.Last().GetProperty("id").GetInt32();
        var body = StudioEndpointsTest.WithProfile(new { classId }, StudioEndpointsTest.Profile("F"));

        // The class booking never reached the studio: the answer says so, with a status the app can act on.
        var failed = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode, await failed.Content.ReadAsStringAsync());
        Assert.AreEqual(1, handler.Dropped, "the write is sent once, never resent by the SDK");

        // The app retries once the connection is back: it books, and is not told it already has the booking.
        handler.Drop = false;
        var retry = await shopper.PostAsJsonAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode, await retry.Content.ReadAsStringAsync());
        var bookingId = (await StudioEndpointsTest.JsonOf(retry)).GetProperty("bookingId").GetString();
        await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
    }
}
