using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class ConvergeTests
{
    private class Record { }

    [Fact]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        Record? stored = null;
        var writes = 0;
        Task<Record?> Find(CancellationToken _) => Task.FromResult(stored);
        async Task<Record> Write(CancellationToken _)
        {
            Interlocked.Increment(ref writes);
            await Task.Delay(50);
            return stored = new Record();
        }

        var results = await Task.WhenAll(
            converge.Once("k", Find, Write, CancellationToken.None),
            converge.Once("k", Find, Write, CancellationToken.None),
            converge.Once("k", Find, Write, CancellationToken.None));

        Assert.Equal(1, writes);
        Assert.Same(results[0], results[1]);
        Assert.Same(results[0], results[2]);
    }

    [Fact]
    public async Task DroppedWriteIsSettledByFindingTheRecord()
    {
        var converge = new Converge();
        var landed = new Record();
        var finds = 0;
        Task<Record?> Find(CancellationToken _) => Task.FromResult(++finds == 1 ? null : landed);
        Task<Record> Write(CancellationToken _) =>
            throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") };

        var result = await converge.Once("k2", Find, Write, CancellationToken.None);

        Assert.Same(landed, result);
    }

    [Fact]
    public async Task RealRefusalWithNoRecordStands()
    {
        var converge = new Converge();
        Task<Record?> Find(CancellationToken _) => Task.FromResult<Record?>(null);
        Task<Record> Write(CancellationToken _) =>
            throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test/") };

        await Assert.ThrowsAsync<MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException>(
            () => converge.Once("k3", Find, Write, CancellationToken.None));
    }

    [Fact]
    public void SettingsValidatorRefusesMissingValuesWithoutEchoingThem()
    {
        var v = new MaxioSettingsValidator();
        Assert.True(v.Validate(null, new MaxioSettings()).Failed);
        Assert.True(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.True(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://x.test" }).Succeeded);
        Assert.True(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }).Succeeded);
        var failed = v.Validate(null, new MaxioSettings { ApiKey = "secret-value", ProductFamilyHandle = "f", BaseUrl = "not a url" });
        Assert.False(string.Join(" ", failed.Failures!).Contains("secret-value"));
    }
}
