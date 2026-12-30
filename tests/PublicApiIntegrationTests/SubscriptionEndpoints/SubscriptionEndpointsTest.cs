using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequireAuthentication(string method, string url)
    {
        var response = await ProgramTest.NewClient.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void SettingsRefuseToStartWhenIncomplete()
    {
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ProductFamilyHandle = "f", Subdomain = "s" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ApiKey = "k", ProductFamilyHandle = " ", Subdomain = "s" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }.Validate());
        new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://localhost:1" }.Validate();
    }

    [TestMethod]
    public async Task ConvergeFindsExistingRecordInsteadOfWritingTwice()
    {
        var converge = new Converge();
        var written = 0;
        string? record = null;
        Task<string?> Find(CancellationToken _) => Task.FromResult(record);
        Task<string> Write(CancellationToken _) { written++; record = "r"; return Task.FromResult("r"); }

        var results = await Task.WhenAll(
            converge.Once("k", Find, Write, CancellationToken.None),
            converge.Once("k", Find, Write, CancellationToken.None),
            converge.Once("k", Find, Write, CancellationToken.None));

        Assert.AreEqual(1, written);
        CollectionAssert.AreEqual(new[] { "r", "r", "r" }, results);
    }
}
