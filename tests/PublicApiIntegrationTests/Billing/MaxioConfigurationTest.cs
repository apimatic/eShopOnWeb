using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

[TestClass]
public class MaxioConfigurationTest
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>("Maxio:" + v.Key, v.Value)))
            .Build();

    [TestMethod]
    public void ValidatorRejectsMissingSettingsNamingEachKey()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings());

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
    }

    [TestMethod]
    public void ValidatorAcceptsBaseUrlInPlaceOfSubdomainAndRejectsAMalformedOne()
    {
        var withBaseUrl = new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://billing.example.test" };
        var malformed = new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "not a url" };
        var blankKey = new MaxioSettings { ApiKey = "   ", ProductFamilyHandle = "f", Subdomain = "s" };

        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, withBaseUrl).Succeeded);
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, malformed).Failed);
        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, blankKey).Failed);
    }

    [TestMethod]
    public async Task BaseAddressIsDerivedFromTheSubdomain()
    {
        var request = await SendReadSite(Config(("ApiKey", "k"), ("Subdomain", "acme-sandbox"), ("ProductFamilyHandle", "f")));

        Assert.AreEqual("https://acme-sandbox.chargify.com/site.json", request);
    }

    [TestMethod]
    public async Task BaseUrlOverrideIsUsedVerbatimInsteadOfTheSubdomain()
    {
        var request = await SendReadSite(Config(("ApiKey", "k"), ("Subdomain", "ignored"), ("ProductFamilyHandle", "f"),
            ("BaseUrl", "https://billing-proxy.example.test/maxio")));

        Assert.AreEqual("https://billing-proxy.example.test/maxio/site.json", request);
    }

    [TestMethod]
    public async Task CredentialsAreTheApiKeyAsBasicUsernameWithPasswordX()
    {
        var recorder = new RecordingHandler();
        var options = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(options, Config(("ApiKey", "the-key"), ("Subdomain", "s"), ("ProductFamilyHandle", "f")));
        await new MaxioAdvancedBillingClient(new HttpClient(recorder), options).Sites.ReadSite();

        Assert.AreEqual("Basic", recorder.Authorization?.Scheme);
        Assert.AreEqual(System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("the-key:x")), recorder.Authorization?.Parameter);
    }

    private static async Task<string> SendReadSite(IConfiguration configuration)
    {
        var recorder = new RecordingHandler();
        var options = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(options, configuration);
        await new MaxioAdvancedBillingClient(new HttpClient(recorder), options).Sites.ReadSite();
        return recorder.LastUri!.ToString();
    }

    /// <summary>Records the outgoing request and answers every call with a minimal site.json body.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public System.Uri? LastUri { get; private set; }
        public System.Net.Http.Headers.AuthenticationHeaderValue? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            LastUri = request.RequestUri;
            Authorization = request.Headers.Authorization;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"site\":{\"id\":1}}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
