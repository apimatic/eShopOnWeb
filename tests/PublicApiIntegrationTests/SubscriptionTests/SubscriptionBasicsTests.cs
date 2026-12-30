using System;
using System.Net.Http;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class SubscriptionBasicsTests
{
    private static SdkConnectionException Dropped() =>
        new("dropped") { Method = HttpMethod.Post, RequestUri = new Uri("https://example.test/subscriptions.json") };

    [TestMethod]
    public void Settings_Validator_Refuses_Missing_Values()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings()).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed); // no subdomain nor base url
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "nope" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }).Succeeded);
    }

    [TestMethod]
    public async Task Converge_Writes_Once_For_Concurrent_Callers_Of_One_Key()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string> Call() => converge.Once<string>("k",
            _ => Task.FromResult(record),
            async _ => { await Task.Delay(50); writes++; record = "made"; return record; },
            default);

        var results = await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        foreach (var r in results) Assert.AreEqual("made", r);
    }

    [TestMethod]
    public async Task Converge_Settles_A_Dropped_Write_By_Finding_The_Record()
    {
        var converge = new Converge();
        string? record = null;
        var result = await converge.Once<string>("k2",
            _ => Task.FromResult(record),
            _ =>
            {
                record = "landed"; // the provider acted, then the connection died
                throw Dropped();
            }, default);
        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task Converge_Rethrows_When_Nothing_Holds_The_Key()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => converge.Once<string>("k3",
            _ => Task.FromResult<string?>(null),
            _ => throw Dropped(), default));
    }
}
