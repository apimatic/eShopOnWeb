using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

/// <summary>
/// Drives the unknown-outcome path through the SDK's HttpClient seam (no Maxio response is fabricated for the
/// real integration; this only fails the connection after a write, which cannot be provoked against the sandbox).
/// </summary>
[TestClass]
public class MaxioBillingUnknownOutcomeTest
{
    private sealed class Handler : HttpMessageHandler
    {
        public int PauseCalls;
        public int SubscriptionReads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/hold.json"))
            {
                PauseCalls++;
                throw new HttpRequestException("connection reset");
            }
            if (path.EndsWith("/site.json"))
                return Task.FromResult(Json("""{"site":{"currency":"USD","relationship_invoicing_enabled":false}}"""));
            if (path.EndsWith("/subscriptions/1.json"))
            {
                // 1st read (ownership): active. Later reads (the re-read after the failure): the pause landed.
                var state = SubscriptionReads++ == 0 ? "active" : "on_hold";
                return Task.FromResult(Json("{\"subscription\":{\"id\":1,\"state\":\"" + state + "\",\"balance_in_cents\":0,\"customer\":{\"reference\":\"shopper@example.com\"},\"product\":{\"id\":2,\"handle\":\"p\"}}}"));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    [TestMethod]
    public async Task PauseWhoseConnectionFailsAfterSendingIsSettledByReReading()
    {
        var handler = new Handler();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Environment = ServerEnvironment.Us,
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var billing = new MaxioBilling(client, null!, null!, new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBilling>.Instance);

        var result = await billing.PauseAsync("Shopper@Example.com", 1, CancellationToken.None);

        Assert.AreEqual("on_hold", result.State);
        Assert.AreEqual(1, handler.PauseCalls, "the write must be sent once, never resent");
    }
}
