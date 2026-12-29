using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            var json = path.Contains("/product_families/") ? """[{"product":{"id":1,"handle":"plan-a","name":"A","price_in_cents":100,"interval":1,"interval_unit":"month"}}]"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static (SubscriptionService Service, StubHandler Handler) Create()
    {
        var handler = new StubHandler();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
        };
        options.Server.Production.Us.BaseUrl = "https://stub.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new SubscriptionService(client, settings, new Converge(), NullLogger<SubscriptionService>.Instance), handler);
    }

    private static readonly CallerIdentity Caller = new("user@example.com", "user@example.com", "User", "Example");

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var (service, handler) = Create();
        var plans = await service.ListPlansAsync(CancellationToken.None);
        Assert.AreEqual("plan-a", plans.Plans.Single().Handle);
        Assert.IsFalse(plans.Truncated);
        StringAssert.Contains(handler.Requests[0].RequestUri!.AbsolutePath, "handle:fam");
    }

    [TestMethod]
    public async Task SubscribeToUnofferedPlanIsRejectedBeforeAnyWrite()
    {
        var (service, handler) = Create();
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => service.SubscribeAsync(Caller, "not-a-plan", CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.BadRequest, ex.Status);
        Assert.IsFalse(handler.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task ConvergeWritesOnceForConcurrentCallersOfOneKey()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;
        Task<string?> Find(CancellationToken _) => Task.FromResult(record);
        async Task<string> Write(CancellationToken _) { Interlocked.Increment(ref writes); await Task.Delay(50); return record = "done"; }

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => converge.Once("k", Find, Write, CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "done"));
    }

    [TestMethod]
    public void SettingsRefuseMissingCredentials()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ProductFamilyHandle = "f", Subdomain = "s" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }.Validate());
        new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://x" }.Validate();
    }
}
