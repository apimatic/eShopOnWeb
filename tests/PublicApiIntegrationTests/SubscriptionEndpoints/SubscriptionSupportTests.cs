using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionSupportTests
{
    [TestMethod]
    public void Settings_require_key_subdomain_and_family()
    {
        Assert.IsFalse(MaxioSettings.IsValid(new MaxioSettings()));
        Assert.IsFalse(MaxioSettings.IsValid(new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }));
        Assert.IsTrue(MaxioSettings.IsValid(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }));
    }

    [TestMethod]
    public void Settings_reject_a_malformed_base_url_override()
    {
        var s = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" };
        Assert.IsFalse(MaxioSettings.IsValid(s));
        s.BaseUrl = "https://example.test";
        Assert.IsTrue(MaxioSettings.IsValid(s));
    }

    [TestMethod]
    public async Task KeyedTurns_serialises_work_for_one_key()
    {
        var turns = new KeyedTurns();
        var running = 0;
        var overlap = false;
        var tasks = Enumerable.Range(0, 8).Select(_ => turns.TakeAsync("k", async () =>
        {
            if (Interlocked.Increment(ref running) > 1) overlap = true;
            await Task.Delay(10);
            Interlocked.Decrement(ref running);
            return 1;
        }, CancellationToken.None));
        await Task.WhenAll(tasks);
        Assert.IsFalse(overlap);
    }
}
