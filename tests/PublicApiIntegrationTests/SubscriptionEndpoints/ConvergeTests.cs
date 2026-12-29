using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ConvergeTests
{
    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string> Run() => converge.Once("k",
            _ => Task.FromResult(record),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); return record = "done"; },
            CancellationToken.None);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Run()));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "done"));
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsTheSuccess()
    {
        var converge = new Converge();
        string? record = null;

        var result = await converge.Once<string>("k",
            _ => Task.FromResult(record),
            _ =>
            {
                record = "landed";
                throw new SdkConnectionException("dropped")
                {
                    Method = HttpMethod.Post,
                    RequestUri = new Uri("http://x/y"),
                };
            },
            CancellationToken.None);

        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyWrite()
    {
        var handler = new StubHandler();
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
        });
        var service = new MaxioSubscriptionService(client, new Converge(),
            Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" }),
            NullLogger<MaxioSubscriptionService>.Instance);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            service.SubscribeAsync(new BillingUser { Id = "u1", Email = "u@example.com" }, "ghost", CancellationToken.None));

        Assert.AreEqual(BillingFailure.InvalidPlan, ex.Failure);
        Assert.IsFalse(handler.Methods.Any(m => m != HttpMethod.Get), "no write may reach the provider");
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentBag<HttpMethod> Methods { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Methods.Add(request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[{\"product\":{\"handle\":\"basic-plan\"}}]", System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }
}
