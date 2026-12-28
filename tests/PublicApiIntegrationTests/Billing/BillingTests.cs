using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

[TestClass]
public class BillingTests
{
    [TestMethod]
    public void MissingSettingsFailFastNamingTheKey()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new[]
        {
            new System.Collections.Generic.KeyValuePair<string, string?>("Maxio:Subdomain", "x"),
            new System.Collections.Generic.KeyValuePair<string, string?>("Maxio:ProductFamilyHandle", "x"),
        }).Build();

        var ex = Assert.ThrowsException<InvalidOperationException>(() => MaxioSettings.Load(config));
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public void BaseUrlMustBeAbsoluteWhenSet()
    {
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not-a-url" };
        Assert.ThrowsException<InvalidOperationException>(settings.Validate);
        settings.BaseUrl = "https://example.test";
        settings.Validate();
    }

    [TestMethod]
    public async Task ConvergeFindsBeforeWritingAndWritesOncePerKey()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string> Call() => converge.Once<string>("k",
            find: _ => Task.FromResult(record),
            write: async _ => { await Task.Delay(20); writes++; return record = "created"; },
            CancellationToken.None);

        var results = await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "created", "created", "created" }, results);
    }

    [TestMethod]
    public async Task ConvergeAnswersWithTheRecordWhenAWriteIsRefusedButLanded()
    {
        var converge = new Converge();
        string? record = null;

        var result = await converge.Once<string>("k2",
            find: _ => Task.FromResult(record),
            write: _ => { record = "landed"; throw new SdkConnectionException("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://x.test") }; },
            CancellationToken.None);

        Assert.AreEqual("landed", result);
    }
}
