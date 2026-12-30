using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class ConvergeTests
{
    private sealed record Record(string Key);

    [Fact]
    public async Task ReturnsExistingRecordWithoutWriting()
    {
        var writes = 0;
        var result = await new Converge().Once("k", () => Task.FromResult<Record?>(new Record("k")), () => { writes++; return Task.FromResult(new Record("new")); });
        Assert.Equal("k", result.Key);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        Record? stored = null;
        var writes = 0;
        var converge = new Converge();
        Task<Record> Call() => converge.Once("k", () => Task.FromResult(stored), async () =>
        {
            writes++;
            await Task.Delay(50);
            return stored = new Record("k");
        });
        var results = await Task.WhenAll(Call(), Call(), Call());
        Assert.Equal(1, writes);
        Assert.All(results, r => Assert.Equal("k", r.Key));
    }

    [Fact]
    public async Task UnknownOutcomeIsSettledByFindingTheRecord()
    {
        Record? stored = null;
        var result = await new Converge().Once("k", () => Task.FromResult(stored), () =>
        {
            stored = new Record("landed"); // the provider acted, then the connection dropped
            throw new BillingException(504, "timeout") { OutcomeUnknown = true };
        });
        Assert.Equal("landed", result.Key);
    }

    [Fact]
    public async Task RealRefusalStands()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => new Converge().Once<Record>("k",
            () => Task.FromResult<Record?>(null), () => throw new BillingException(422, "nope", 422)));
        Assert.Equal(422, ex.StatusCode);
    }
}
