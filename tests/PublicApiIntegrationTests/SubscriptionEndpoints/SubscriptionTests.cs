using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task EndpointsRequireJwt(string method, string route)
    {
        var client = ProgramTest.NewClient;
        var response = await client.SendAsync(new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void SettingsValidatorNamesMissingKeysWithoutValues()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = " " });
        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public void SettingsValidatorAcceptsCompleteSettingsAndOptionalBaseUrl()
    {
        var s = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "https://example.test" };
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, s).Succeeded);
        s.BaseUrl = "not a url";
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, s).Failed);
    }

    [TestMethod]
    public async Task ConvergeAnswersWithTheRecordTheProviderHoldsAfterARefusedWrite()
    {
        var converge = new Converge();
        var held = (string?)null;
        var result = await converge.Once<string>("k",
            find: _ => Task.FromResult(held),
            write: _ =>
            {
                held = "exists";   // the write landed, but the caller is told it was refused
                throw new SubscriptionException(409, "taken", fromProvider: true);
            }, default);
        Assert.AreEqual("exists", result);
    }

    [TestMethod]
    public async Task ConvergeWritesOnceForConcurrentCallers()
    {
        var converge = new Converge();
        string? held = null;
        var writes = 0;
        Task<string> Call() => converge.Once<string>("same",
            find: _ => Task.FromResult(held),
            write: async _ => { await Task.Delay(50); writes++; return held = "made"; }, default);
        var all = await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "made", "made", "made" }, all);
    }

    [TestMethod]
    public async Task ConvergeKeepsARealRefusal()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SubscriptionException>(() => converge.Once<string>("k",
            find: _ => Task.FromResult<string?>(null),
            write: _ => throw new SubscriptionException(422, "no", fromProvider: true), default));
    }
}
