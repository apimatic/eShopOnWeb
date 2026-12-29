using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.UnitTests.Payments;

public record StubCall(HttpMethod Method, string Path, string Query, string? Body, string? RequestId, string? Prefer, Uri Uri);

/// <summary>Stands in for api-m.sandbox.paypal.com at the HttpClient seam of the SDK client.</summary>
public sealed class PayPalStub : HttpMessageHandler
{
    public List<StubCall> Calls { get; } = new();
    public Func<StubCall, (HttpStatusCode, string)?> Responder { get; set; } = _ => null;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : request.Content.ReadAsStringAsync(ct).Result;
        request.Headers.TryGetValues("PayPal-Request-Id", out var rid);
        request.Headers.TryGetValues("Prefer", out var prefer);
        var call = new StubCall(request.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query, body, rid?.FirstOrDefault(), prefer?.FirstOrDefault(), request.RequestUri);
        lock (Calls) Calls.Add(call);
        (HttpStatusCode, string) answer;
        if (call.Path.EndsWith("/v1/oauth2/token")) answer = (HttpStatusCode.OK, """{"access_token":"stub-token","token_type":"Bearer","expires_in":3600}""");
        else answer = Responder(call) ?? (HttpStatusCode.NotFound, """{"name":"RESOURCE_NOT_FOUND","message":"stub: no route","debug_id":"stub"}""");
        return Task.FromResult(new HttpResponseMessage(answer.Item1)
        {
            Content = new StringContent(answer.Item2, Encoding.UTF8, "application/json"),
            RequestMessage = request
        });
    }
}

public sealed class FixedClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class PaymentHarness : IDisposable
{
    public PayPalStub Stub { get; } = new();
    public FixedClock Clock { get; } = new();
    public ServiceProvider Provider { get; }

    public PaymentHarness(string? baseUrl = "http://paypal.stub/gateway/")
    {
        var settings = new Dictionary<string, string?>
        {
            ["PayPal:ClientId"] = "unit-client", ["PayPal:ClientSecret"] = "unit-secret",
            ["PayPal:Environment"] = "sandbox", ["PayPal:Currency"] = "USD", ["PayPal:BaseUrl"] = baseUrl
        };
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(cfg);
        var db = Guid.NewGuid().ToString();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(db));
        services.AddSingleton<TimeProvider>(Clock);
        services.AddPayPalPayments();
        services.AddHttpClient(PayPalServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Stub);
        Provider = services.BuildServiceProvider();
    }

    public IServiceScope Scope() => Provider.CreateScope();

    public async Task<int> SeedOrder(string buyer, decimal unitPrice = 19.5m, int units = 2)
    {
        using var s = Scope();
        var ctx = s.ServiceProvider.GetRequiredService<CatalogContext>();
        var order = new Order(buyer, new Address("s", "c", "st", "co", "z"),
            new List<OrderItem> { new(new CatalogItemOrdered(1, "thing", "p.png"), unitPrice, units) });
        ctx.Orders.Add(order);
        await ctx.SaveChangesAsync();
        return order.Id;
    }

    public void Dispose() => Provider.Dispose();

    public const string Auth = """{"id":"AUTH1","status":"CREATED","amount":{"currency_code":"USD","value":"39.00"},"create_time":"2026-01-01T00:00:00Z","expiration_time":"2026-01-30T00:00:00Z"}""";

    public static string OrderWithAuthorization(string value = "39.00", string status = "CREATED") =>
        $$$"""{"id":"PPORDER1","status":"COMPLETED","payment_source":{"card":{"last_digits":"1111","brand":"VISA","expiry":"2030-12"}},"purchase_units":[{"payments":{"authorizations":[{"id":"AUTH1","status":"{{{status}}}","amount":{"currency_code":"USD","value":"{{{value}}}"},"create_time":"2026-01-01T00:00:00Z","expiration_time":"2026-01-30T00:00:00Z"}]}}]}""";
}
