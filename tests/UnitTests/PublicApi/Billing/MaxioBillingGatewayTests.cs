using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Billing;

/// <summary>The gateway as registered by the application, with the network replaced by a stub.</summary>
public class MaxioBillingGatewayTests
{
    private readonly List<(HttpMethod Method, Uri Uri, string? Authorization, string? Body)> _sent = new();

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndSendsTheApiKey()
    {
        var gateway = Gateway(_ => Json(HttpStatusCode.OK, "[]"), baseUrl: null);

        await gateway.ListPlansAsync(CancellationToken.None);

        var request = Assert.Single(_sent);
        Assert.Equal("my-site.chargify.com", request.Uri.Host);
        Assert.Equal("/product_families/handle%3Amy-family/products.json", request.Uri.AbsolutePath);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("my-key:x")), request.Authorization);
    }

    [Fact]
    public async Task UsesTheBaseUrlOverrideAsGiven()
    {
        var gateway = Gateway(_ => Json(HttpStatusCode.OK, "[]"), baseUrl: "http://localhost:9999/maxio");

        await gateway.ListPlansAsync(CancellationToken.None);

        Assert.StartsWith("http://localhost:9999/maxio/product_families/", Assert.Single(_sent).Uri.ToString());
    }

    [Fact]
    public async Task SubscribesOnInvoiceWithTheGivenReference()
    {
        var gateway = Gateway(_ => Json(HttpStatusCode.Created,
            """{"subscription":{"id":7,"state":"active","reference":"ref-1","product_price_in_cents":2900}}"""));

        var created = await gateway.CreateSubscriptionAsync(42, "basic", "ref-1", CancellationToken.None);

        Assert.Equal(7, created.Id);
        Assert.Equal(2900, created.PriceInCents);
        var body = Assert.Single(_sent).Body!;
        Assert.Contains("\"product_handle\":\"basic\"", body);
        Assert.Contains("\"customer_id\":42", body);
        Assert.Contains("\"reference\":\"ref-1\"", body);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", body);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task SendsAWriteOnceAndReportsItsOutcomeAsUnknownOnServerFailure(HttpStatusCode status)
    {
        var gateway = Gateway(_ => Json(status, "{}"));

        var ex = await Assert.ThrowsAsync<BillingException>(
            () => gateway.CreateSubscriptionAsync(42, "basic", "ref-1", CancellationToken.None));

        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(BillingError.Unavailable, ex.Error);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task ReportsADroppedConnectionOnAWriteAsUnknown()
    {
        var gateway = Gateway(_ => throw new HttpRequestException("connection reset"));

        var ex = await Assert.ThrowsAsync<BillingException>(() => gateway.CreateCustomerAsync(
            new NewBillingCustomer("a@b.c", "a@b.c", "a", "b"), CancellationToken.None));

        Assert.True(ex.OutcomeUnknown);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task ReportsAnUnreadableSuccessOnAWriteAsUnknown()
    {
        var gateway = Gateway(_ => Json(HttpStatusCode.Created, "not json"));

        var ex = await Assert.ThrowsAsync<BillingException>(
            () => gateway.CreateSubscriptionAsync(42, "basic", "ref-1", CancellationToken.None));

        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task PassesOnTheReasonsForARefusal()
    {
        var gateway = Gateway(_ => Json(HttpStatusCode.UnprocessableEntity,
            """{"errors":["No payment method was on file."]}"""));

        var ex = await Assert.ThrowsAsync<BillingException>(
            () => gateway.CreateSubscriptionAsync(42, "basic", "ref-1", CancellationToken.None));

        Assert.Equal(BillingError.Rejected, ex.Error);
        Assert.False(ex.OutcomeUnknown);
        Assert.Contains("No payment method was on file.", ex.Message);
    }

    [Fact]
    public async Task ReportsBadCredentialsAsMisconfiguration()
    {
        var gateway = Gateway(_ => Json(HttpStatusCode.Unauthorized, "{}"));

        var ex = await Assert.ThrowsAsync<BillingException>(
            () => gateway.ListSubscriptionsAsync(1, CancellationToken.None));

        Assert.Equal(BillingError.Misconfigured, ex.Error);
    }

    [Fact]
    public async Task TreatsOnlyNotFoundAsAMissingCustomer()
    {
        var missing = Gateway(_ => Json(HttpStatusCode.NotFound, "{}"));
        Assert.Null(await missing.FindCustomerAsync("a@b.c", CancellationToken.None));

        var broken = Gateway(_ => Json(HttpStatusCode.OK, "not json"));
        await Assert.ThrowsAsync<BillingException>(() => broken.FindCustomerAsync("a@b.c", CancellationToken.None));
    }

    [Theory]
    [InlineData("Maxio:ApiKey")]
    [InlineData("Maxio:ProductFamilyHandle")]
    [InlineData("Maxio:Subdomain")]
    public void RefusesSettingsWithAMissingValue(string missing)
    {
        var settings = Settings(baseUrl: null);
        settings[missing] = " ";
        using var provider = Provider(settings, _ => Json(HttpStatusCode.OK, "[]"));

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<MaxioOptions>>().Value);

        Assert.Contains(missing, ex.Message);
    }

    private IBillingGateway Gateway(Func<HttpRequestMessage, HttpResponseMessage> respond,
        string? baseUrl = "http://maxio.invalid")
    {
        var provider = Provider(Settings(baseUrl), respond);
        return provider.CreateScope().ServiceProvider.GetRequiredService<IBillingGateway>();
    }

    private static Dictionary<string, string?> Settings(string? baseUrl) => new()
    {
        ["Maxio:ApiKey"] = "my-key",
        ["Maxio:Subdomain"] = "my-site",
        ["Maxio:ProductFamilyHandle"] = "my-family",
        ["Maxio:BaseUrl"] = baseUrl
    };

    private ServiceProvider Provider(Dictionary<string, string?> settings,
        Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("gateway"));
        services.AddMaxioBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(_sent, respond));
        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(
        List<(HttpMethod, Uri, string?, string?)> sent,
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            sent.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            var response = respond(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
