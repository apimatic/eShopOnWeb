using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// A write whose connection fails may still have landed: the gateway must re-read before it answers.
/// The connection is dropped at the HttpClient seam (the SDK itself is real); no Maxio response is faked.
/// </summary>
[TestClass]
public class UnknownOutcomeTests
{
    private sealed class DroppedConnection : HttpMessageHandler
    {
        public int Sends;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sends);
            throw new HttpRequestException("connection reset");
        }
    }

    private static (MaxioGateway Gateway, DroppedConnection Handler) NewGateway()
    {
        var handler = new DroppedConnection();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "unused", Password = "x" },
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return (new MaxioGateway(client, NullLogger<MaxioGateway>.Instance), handler);
    }

    private static Task<SubscriptionResponse> Write(MaxioGateway gw, Func<CancellationToken, Task<SubscriptionResponse?>> reconcile, Func<Task> unknown) =>
        gw.CallRawAsync("CreateSubscription",
            c => gw.Client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { ProductHandle = "x" } },
                }, MaxioGateway.NoRetry, c),
            CancellationToken.None, reconcile, unknown);

    [TestMethod]
    public async Task ConnectionFailureOnAWriteIsSettledByTheReRead()
    {
        var (gw, handler) = NewGateway();
        var reread = false;
        var result = await Write(gw,
            _ => { reread = true; return Task.FromResult<SubscriptionResponse?>(new SubscriptionResponse { Subscription = new Subscription { Id = 42 } }); },
            () => Task.CompletedTask);
        Assert.IsTrue(reread);
        Assert.AreEqual(42, result.Subscription!.Id);
        Assert.AreEqual(1, handler.Sends, "a write is never resent by the SDK");
    }

    [TestMethod]
    public async Task ConnectionFailureWithNothingFoundIsAnUnknownOutcomeNeverASuccess()
    {
        var (gw, handler) = NewGateway();
        var markedUnknown = false;
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Write(gw,
            _ => Task.FromResult<SubscriptionResponse?>(null),
            () => { markedUnknown = true; return Task.CompletedTask; }));
        Assert.AreEqual(503, ex.StatusCode);
        Assert.IsTrue(markedUnknown);
        Assert.AreEqual(1, handler.Sends);
    }

    [TestMethod]
    public async Task ConnectionFailureOnARead_IsAnswered502()
    {
        var (gw, _) = NewGateway();
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => gw.CallRawAsync("ReadSubscription",
            c => gw.Client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = 1 },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }, c),
            CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode);
    }
}
