using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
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
        var client = ProgramTest.NewClient;
        var response = await client.SendAsync(new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ConvergeRunsOneWriteForRepeatedCallersAndFreesKeys()
    {
        var converge = new Converge();
        string? stored = null;
        var writes = 0;
        Task<string?> Find(CancellationToken _) => Task.FromResult(stored);
        async Task<string> Write(CancellationToken _) { await Task.Delay(50); writes++; return stored = "done"; }

        var results = await Task.WhenAll(
            converge.Once("k", Find, Write, default), converge.Once("k", Find, Write, default), converge.Once("k", Find, Write, default));

        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "done", "done", "done" }, results);
    }

    [TestMethod]
    public async Task ConvergeFindsRecordAfterAmbiguousWriteFailure()
    {
        var converge = new Converge();
        string? stored = null;
        var result = await converge.Once<string>("k", _ => Task.FromResult(stored),
            _ => { stored = "landed"; throw new SubscriptionException(502, "dropped", true); }, default);
        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public void SettingsFailFastOnBlankValues()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ApiKey = "k", Subdomain = " ", ProductFamilyHandle = "f" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }.Validate());
        new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }.Validate();
    }
}
