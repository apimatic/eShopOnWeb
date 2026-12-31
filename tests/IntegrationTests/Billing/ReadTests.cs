#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class ReadTests
{
    private readonly FakeMaxio _maxio = new();

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        _maxio.Products.Add(FakeMaxio.Product("old", 100, archived: true));
        using var host = new BillingHost(_maxio);

        var list = await host.Billing.ListPlansAsync();

        Assert.Equal(new[] { "basic", "pro" }, list.Plans.Select(p => p.Handle));
        Assert.Equal((29m, "USD", 1, "month"), (list.Plans[0].Price, list.Plans[0].Currency, list.Plans[0].Interval, list.Plans[0].IntervalUnit));
        Assert.False(list.IsTruncated);
        var request = _maxio.Requests.Single(r => r.Uri.AbsolutePath.Contains("product_families"));
        Assert.Equal("my-site.chargify.com", request.Uri.Host);
        Assert.Contains("handle:my-family", System.Uri.UnescapeDataString(request.Uri.AbsolutePath));
        Assert.Equal("Basic " + System.Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Auth);
    }

    [Fact]
    public async Task ReportsWhenThePlanListIsCutShort()
    {
        _maxio.Products.Clear();
        _maxio.Products.AddRange(Enumerable.Range(0, 2100).Select(i => FakeMaxio.Product($"plan-{i}", i)));
        using var host = new BillingHost(_maxio);

        var list = await host.Billing.ListPlansAsync();

        Assert.True(list.IsTruncated);
        Assert.Equal(2000, list.Plans.Count);
        var ex = await Assert.ThrowsAsync<BillingException>(() => host.Billing.SubscribeAsync(BillingHost.User, "plan-2099"));
        Assert.Equal(BillingError.ProviderFailure, ex.Error);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenTheSiteCannotBeRead()
    {
        _maxio.Before = r => Task.FromResult(r.RequestUri!.AbsolutePath.EndsWith("/site.json") ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null);
        using var host = new BillingHost(_maxio);

        Assert.All((await host.Billing.ListPlansAsync()).Plans, plan => Assert.Null(plan.Currency));
    }

    [Theory]
    [InlineData("https://proxy.example.com/maxio")]
    [InlineData("http://localhost:1234")]
    public async Task UsesBaseUrlInsteadOfSubdomain(string baseUrl)
    {
        using var host = new BillingHost(_maxio, settings: new Dictionary<string, string?> { ["Maxio:Subdomain"] = "ignored", ["Maxio:BaseUrl"] = baseUrl });

        await host.Billing.ListPlansAsync();

        Assert.All(_maxio.Requests, r => Assert.StartsWith(baseUrl + "/", r.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task UserWithoutCustomerHasNoSubscriptions()
    {
        using var host = new BillingHost(_maxio);

        Assert.Empty(await host.Billing.ListSubscriptionsAsync(BillingHost.User));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingError.ProviderFailure)]
    [InlineData(HttpStatusCode.NotFound, BillingError.ProviderFailure)]
    [InlineData(HttpStatusCode.InternalServerError, BillingError.Unavailable)]
    public async Task ProviderFailuresAreTranslated(HttpStatusCode status, BillingError expected)
    {
        _maxio.Before = _ => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(status));
        using var host = new BillingHost(_maxio);

        var ex = await Assert.ThrowsAsync<BillingException>(() => host.Billing.ListPlansAsync());

        Assert.Equal(expected, ex.Error);
        Assert.DoesNotContain("Maxio", ex.Message);
    }

    [Fact]
    public async Task AFailedLookupIsNotReportedAsNoSubscriptions()
    {
        _maxio.Before = r => Task.FromResult(r.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html/>") } : null);
        using var host = new BillingHost(_maxio);

        await Assert.ThrowsAsync<BillingException>(() => host.Billing.ListSubscriptionsAsync(BillingHost.User));
    }
}
