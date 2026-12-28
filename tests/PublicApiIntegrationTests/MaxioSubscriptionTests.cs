using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.ComponentModel.DataAnnotations;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Xunit;

namespace PublicApiIntegrationTests;

public class MaxioSubscriptionTests
{
    [Fact]
    public async Task Converge_runs_one_write_for_concurrent_callers_of_one_key()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;
        Task<string?> Find(CancellationToken _) => Task.FromResult(record);
        async Task<string> Write(CancellationToken _) { await Task.Delay(50); Interlocked.Increment(ref writes); return record = "done"; }

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => converge.Once("k", Find, Write, default)));

        Assert.Equal(1, writes);
        Assert.All(results, r => Assert.Equal("done", r));
    }

    [Fact]
    public void Settings_require_key_family_and_site_or_baseurl()
    {
        (string? key, string? pf, string? site, string? url, bool valid)[] cases =
        {
            (null, "pf", "site", null, false),
            ("key", null, "site", null, false),
            ("key", "pf", null, null, false),
            ("key", "pf", "site", null, true),
            ("key", "pf", null, "https://example.test/", true),
        };
        foreach (var c in cases)
        {
            var s = new MaxioSettings { ApiKey = c.key, ProductFamilyHandle = c.pf, Subdomain = c.site, BaseUrl = c.url };
            Assert.Equal(c.valid, !s.Validate(new ValidationContext(s)).Any());
        }
    }
}
