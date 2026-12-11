using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioTests
{
    [Theory]
    [InlineData(null, "site", "family", null, "Maxio:ApiKey")]
    [InlineData("k", "site", " ", null, "Maxio:ProductFamilyHandle")]
    [InlineData("k", null, "family", null, "Maxio:Subdomain")]
    [InlineData("k", "site", "family", "not-a-url", "Maxio:BaseUrl")]
    public void Settings_Validate_NamesTheMissingKey(string? key, string? site, string? family, string? baseUrl, string expected)
    {
        var settings = new MaxioSettings { ApiKey = key, Subdomain = site, ProductFamilyHandle = family, BaseUrl = baseUrl };
        var ex = Assert.Throws<InvalidOperationException>(settings.Validate);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Settings_Validate_AcceptsBaseUrlInsteadOfSubdomain()
    {
        new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }.Validate();
    }

    [Fact]
    public async Task Converge_ConcurrentCallersOfOneKey_WriteOnce()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string?> Find(CancellationToken _) => Task.FromResult(record);
        async Task<string> Write(CancellationToken _)
        {
            Interlocked.Increment(ref writes);
            await Task.Delay(50);
            return record = "created";
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => converge.Once("k", Find, Write, CancellationToken.None)));

        Assert.Equal(1, writes);
        Assert.All(results, r => Assert.Equal("created", r));
    }

    [Fact]
    public async Task Converge_DroppedWriteThatLanded_IsReportedAsSuccess()
    {
        var converge = new Converge();
        string? record = null;

        var result = await converge.Once<string>("k",
            _ => Task.FromResult(record),
            _ =>
            {
                record = "landed"; // the provider acted, then the connection died
                throw new SdkConnectionException("dropped") { Method = HttpMethod.Post, RequestUri = new Uri("https://example.test/x") };
            },
            CancellationToken.None);

        Assert.Equal("landed", result);
    }

    [Fact]
    public async Task Converge_DroppedWriteThatDidNotLand_Throws()
    {
        var converge = new Converge();
        await Assert.ThrowsAsync<SdkConnectionException>(() => converge.Once<string>("k",
            _ => Task.FromResult<string?>(null),
            _ => throw new SdkConnectionException("dropped") { Method = HttpMethod.Post, RequestUri = new Uri("https://example.test/x") },
            CancellationToken.None));
    }
}
