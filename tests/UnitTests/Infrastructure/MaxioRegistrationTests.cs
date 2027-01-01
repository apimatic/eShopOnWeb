using System.Net;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.eShopWeb.Infrastructure.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioRegistrationTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
            .Build();

    private static async Task<Uri> FirstRequestUriAsync(IConfiguration config)
    {
        var handler = new StubHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptions(config);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);

        var client = services.BuildServiceProvider().GetRequiredService<MaxioAdvancedBillingClient>();
        await client.ProductFamilies.ListProductsForProductFamily(
            new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:x" });
        return handler.Requests.Single().RequestUri!;
    }

    [Fact]
    public async Task DerivesBaseAddressFromSubdomain()
    {
        var uri = await FirstRequestUriAsync(Config(("Maxio:ApiKey", "k"), ("Maxio:Subdomain", "my-site"), ("Maxio:ProductFamilyHandle", "fam")));
        Assert.Equal("my-site.chargify.com", uri.Host);
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        var uri = await FirstRequestUriAsync(Config(("Maxio:ApiKey", "k"), ("Maxio:Subdomain", "my-site"),
            ("Maxio:ProductFamilyHandle", "fam"), ("Maxio:BaseUrl", "http://localhost:9999")));
        Assert.Equal("localhost", uri.Host);
        Assert.Equal(9999, uri.Port);
    }

    [Theory]
    [InlineData("Maxio:ApiKey")]
    [InlineData("Maxio:ProductFamilyHandle")]
    [InlineData("Maxio:Subdomain")]
    public void MissingSettingRefusesToStart(string missing)
    {
        var values = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "k", ["Maxio:Subdomain"] = "s", ["Maxio:ProductFamilyHandle"] = "f",
        };
        values[missing] = " ";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddMaxioSubscriptions(config));
        Assert.Contains(missing, ex.Message);
    }

    [Fact]
    public void SubdomainIsNotRequiredWhenBaseUrlIsSet()
    {
        var config = Config(("Maxio:ApiKey", "k"), ("Maxio:ProductFamilyHandle", "f"), ("Maxio:BaseUrl", "http://localhost:1"));
        new ServiceCollection().AddMaxioSubscriptions(config);
    }
}
