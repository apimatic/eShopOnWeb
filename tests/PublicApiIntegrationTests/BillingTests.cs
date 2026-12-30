using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class BillingTests
{
    [TestMethod]
    [DataRow(null, "sub", "US")]
    [DataRow("  ", "sub", "US")]
    [DataRow("key", null, "US")]
    [DataRow("key", "sub", null)]
    [DataRow("key", "sub", "MARS")]
    public void Settings_refuse_missing_or_invalid_values(string? key, string? sub, string? env)
    {
        var settings = new MaxioSettings { ApiKey = key, Subdomain = sub, Environment = env };
        Assert.ThrowsException<InvalidOperationException>(settings.Validate);
    }

    [TestMethod]
    public void Settings_accept_a_complete_configuration_and_optional_base_url()
    {
        new MaxioSettings { ApiKey = "k", Subdomain = "s", Environment = "eu", BaseUrl = "https://example.test" }.Validate();
        Assert.ThrowsException<InvalidOperationException>(new MaxioSettings { ApiKey = "k", Subdomain = "s", Environment = "us", BaseUrl = "nope" }.Validate);
    }

    [TestMethod]
    public async Task Converge_writes_once_for_concurrent_callers_of_one_key()
    {
        var converge = new Converge();
        string? record = null;
        int writes = 0;

        Task<string> Call() => converge.Once("k",
            _ => Task.FromResult(record),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); record = "done"; return record; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        foreach (var r in results) Assert.AreEqual("done", r);
    }

    [TestMethod]
    public async Task Converge_answers_with_the_record_when_the_write_fails_after_landing()
    {
        var converge = new Converge();
        string? record = null;
        var result = await converge.Once("k2",
            _ => Task.FromResult(record),
            _ => { record = "landed"; throw new BillingException(502, "connection dropped"); },
            CancellationToken.None);
        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task Converge_keeps_the_error_when_nothing_landed()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<BillingException>(() => converge.Once<string>("k3",
            _ => Task.FromResult<string?>(null),
            _ => throw new BillingException(422, "refused"),
            CancellationToken.None));
    }
}
