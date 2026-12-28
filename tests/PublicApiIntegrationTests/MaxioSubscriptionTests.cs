using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioSubscriptionTests
{
    [TestMethod]
    public async Task Converge_runs_one_write_for_concurrent_callers_of_one_key()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;
        Task<string?> Find(CancellationToken _) => Task.FromResult(record);
        async Task<string> Write(CancellationToken _) { await Task.Delay(50); Interlocked.Increment(ref writes); return record = "done"; }

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => converge.Once("k", Find, Write, default)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "done"));
    }

    [TestMethod]
    [DataRow(null, "pf", "site", null, false)]
    [DataRow("key", null, "site", null, false)]
    [DataRow("key", "pf", null, null, false)]
    [DataRow("key", "pf", "site", null, true)]
    [DataRow("key", "pf", null, "https://example.test/", true)]
    public void Settings_require_key_family_and_site_or_baseurl(string? key, string? pf, string? site, string? url, bool valid)
    {
        var s = new MaxioSettings { ApiKey = key, ProductFamilyHandle = pf, Subdomain = site, BaseUrl = url };
        Assert.AreEqual(valid, !s.Validate(new ValidationContext(s)).Any());
    }
}
