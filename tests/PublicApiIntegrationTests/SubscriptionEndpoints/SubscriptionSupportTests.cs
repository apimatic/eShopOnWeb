using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionSupportTests
{
    private static MaxioOptions Valid() => new() { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };

    [TestMethod]
    public void Validator_accepts_complete_options() =>
        Assert.IsTrue(new MaxioOptionsValidator().Validate(null, Valid()).Succeeded);

    [TestMethod]
    public void Validator_rejects_blank_parts_and_names_keys_only()
    {
        var o = Valid(); o.ApiKey = " "; o.Subdomain = null;
        var r = new MaxioOptionsValidator().Validate(null, o);
        Assert.IsTrue(r.Failed);
        StringAssert.Contains(r.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(r.FailureMessage, "Maxio:Subdomain");
    }

    [TestMethod]
    public void Validator_allows_BaseUrl_instead_of_subdomain()
    {
        var o = Valid(); o.Subdomain = null; o.BaseUrl = "https://example.test";
        Assert.IsTrue(new MaxioOptionsValidator().Validate(null, o).Succeeded);
    }

    [TestMethod]
    public async Task Converge_writes_once_for_concurrent_callers()
    {
        var c = new Converge();
        string? stored = null; var writes = 0;
        Task<string> Call() => c.Once<string>("k",
            _ => Task.FromResult(stored),
            async _ => { await Task.Delay(50); writes++; return stored = "x"; }, CancellationToken.None);
        await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
    }

    [TestMethod]
    public async Task Converge_returns_record_found_after_unknown_outcome()
    {
        var c = new Converge();
        string? stored = null;
        var result = await c.Once<string>("k2", _ => Task.FromResult(stored),
            _ => { stored = "landed"; throw new SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") }; }, CancellationToken.None);
        Assert.AreEqual("landed", result);
    }
}
