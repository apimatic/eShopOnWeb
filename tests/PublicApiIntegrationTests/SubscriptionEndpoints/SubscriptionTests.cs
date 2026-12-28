using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequiresJwt(string method, string route)
    {
        var response = await ProgramTest.NewClient.SendAsync(new HttpRequestMessage(new HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void SettingsValidationNamesMissingKeys()
    {
        var missing = new MaxioSettings().Validate();
        CollectionAssert.AreEquivalent(new[] { "Maxio:ApiKey", "Maxio:ProductFamilyHandle", "Maxio:Subdomain (or Maxio:BaseUrl)" }, new System.Collections.Generic.List<string>(missing));
        Assert.AreEqual(0, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://x" }.Validate().Count);
    }

    [TestMethod]
    public async Task ConvergeWritesOnceForConcurrentCallersOfOneKey()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string> Call() => converge.Once("k",
            _ => Task.FromResult(record),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); record = "done"; return record; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());

        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "done", "done", "done" }, results);
    }

    [TestMethod]
    public async Task ConvergeAnswersWithTheRecordWhenAWriteDiesAfterItLanded()
    {
        var converge = new Converge();
        string? record = null;

        var result = await converge.Once("k2",
            _ => Task.FromResult(record),
            _ => { record = "landed"; throw new SdkConnectionException("dropped") { Method = HttpMethod.Post, RequestUri = new Uri("https://x.test/") }; },
            CancellationToken.None);

        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task ConvergeRethrowsWhenNothingHoldsTheKey()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => converge.Once<string>("k3",
            _ => Task.FromResult<string?>(null),
            _ => throw new SdkConnectionException("dropped") { Method = HttpMethod.Post, RequestUri = new Uri("https://x.test/") },
            CancellationToken.None));
    }
}
