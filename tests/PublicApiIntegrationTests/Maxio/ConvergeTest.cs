using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

[TestClass]
public class ConvergeTest
{
    private sealed class Record
    {
        public int N { get; init; }
    }

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnce()
    {
        var converge = new Converge();
        Record? stored = null;
        var writes = 0;

        Task<Record?> Find(CancellationToken _) => Task.FromResult(stored);
        async Task<Record> Write(CancellationToken _)
        {
            await Task.Delay(50);
            Interlocked.Increment(ref writes);
            stored = new Record { N = writes };
            return stored;
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => converge.Once("k", Find, Write, CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => ReferenceEquals(r, results[0])));
    }

    [TestMethod]
    public async Task RefusedWriteThatLandedIsAnsweredWithTheRecord()
    {
        var converge = new Converge();
        var calls = new List<string>();
        Record? stored = null;

        Task<Record?> Find(CancellationToken _)
        {
            calls.Add("find");
            return Task.FromResult(stored);
        }
        Task<Record> Write(CancellationToken _)
        {
            calls.Add("write");
            stored = new Record { N = 1 };
            throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped")
            {
                Method = System.Net.Http.HttpMethod.Post,
                RequestUri = new System.Uri("https://example.test/x"),
            };
        }

        var result = await converge.Once("k2", Find, Write, CancellationToken.None);

        Assert.AreSame(stored, result);
        CollectionAssert.AreEqual(new[] { "find", "write", "find" }, calls);
    }
}
