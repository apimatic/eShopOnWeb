using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class FakeMaxioHandler : HttpMessageHandler
{
    public const string BaseUrl = "https://maxio.invalid/billing/v1";
    public const string FamilyHandle = "test-membership";
    public const string ProductsRoute = $"product_families/handle:{FamilyHandle}/products.json";
    public const string AvailablePlan = "monthly-membership";
    public const string ArchivedPlan = "archived-membership";
    public const string CardRequiredPlan = "card-required-membership";
    public const long FirstSubscriptionId = 1001;

    private static readonly Uri BaseUri = new(BaseUrl + "/");
    private static readonly JsonSerializerOptions WireJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly Product Monthly = new(AvailablePlan, "Monthly Membership", 1299, 1, "month", null, false);

    private readonly object _sync = new();
    private readonly Dictionary<string, Customer> _customers = new();
    private readonly List<Subscription> _subscriptions = new();
    private readonly ConcurrentQueue<(HttpMethod Method, string Route)> _requests = new();
    private readonly ConcurrentQueue<string?> _paymentMethods = new();
    private volatile bool _subscriptionsRevealed;

    public bool HoldSubscriptionWrite { get; set; }
    public bool LoseSubscriptionWriteResponse { get; set; }
    public bool RelationshipInvoicingEnabled { get; set; } = true;
    public TaskCompletionSource<bool> SubscriptionWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> ReleaseSubscriptionWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public (HttpMethod Method, string Route)[] Requests => _requests.ToArray();
    public string?[] PaymentMethods => _paymentMethods.ToArray();

    public void RevealSubscriptions() => _subscriptionsRevealed = true;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.GetLeftPart(UriPartial.Authority) != BaseUri.GetLeftPart(UriPartial.Authority)
            || !uri.AbsolutePath.StartsWith(BaseUri.AbsolutePath, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Maxio URL did not use the configured host and API prefix.");
        }
        var route = uri.AbsolutePath[BaseUri.AbsolutePath.Length..];
        _requests.Enqueue((request.Method, route));

        switch (request.Method.Method, route)
        {
            case ("GET", ProductsRoute):
                return Json(new[]
                {
                    new { product = Monthly },
                    new { product = Monthly with { Handle = ArchivedPlan, ArchivedAt = DateTimeOffset.UnixEpoch } },
                    new { product = Monthly with { Handle = CardRequiredPlan, RequireCreditCard = true } },
                });
            case ("GET", "site.json"):
                return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = RelationshipInvoicingEnabled } });
            case ("GET", "customers/lookup.json"):
                var reference = QueryHelpers.ParseQuery(uri.Query)["reference"].ToString();
                lock (_sync)
                {
                    return _customers.TryGetValue(reference, out var customer)
                        ? Json(new { customer })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            case ("POST", "customers.json"):
                var customerRequest = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken))
                    .GetProperty("customer");
                lock (_sync)
                {
                    var customer = new Customer(_customers.Count + 1, customerRequest.GetProperty("reference").GetString()!);
                    _customers.Add(customer.Reference, customer);
                    return Json(new { customer }, HttpStatusCode.Created);
                }
            case ("POST", "subscriptions.json"):
                var signup = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken))
                    .GetProperty("subscription");
                _paymentMethods.Enqueue(signup.TryGetProperty("payment_collection_method", out var method) ? method.GetString() : null);
                SubscriptionWriteStarted.TrySetResult(true);
                if (HoldSubscriptionWrite)
                    await ReleaseSubscriptionWrite.Task.WaitAsync(cancellationToken);

                lock (_sync)
                {
                    var customer = _customers.Values.Single(x => x.Id == signup.GetProperty("customer_id").GetInt64());
                    var product = Monthly with { Handle = signup.GetProperty("product_handle").GetString()! };
                    var subscription = new Subscription(FirstSubscriptionId + _subscriptions.Count, product, customer,
                        signup.GetProperty("reference").GetString()!, "active", product.PriceInCents, "CAD");
                    _subscriptions.Add(subscription);
                    // The provider accepted the write even though the response does not identify the new subscription.
                    return LoseSubscriptionWriteResponse
                        ? Json(new { subscription = (object?)null }, HttpStatusCode.Created)
                        : Json(new { subscription }, HttpStatusCode.Created);
                }
            case ("GET", _) when route.StartsWith("customers/", StringComparison.Ordinal)
                && route.EndsWith("/subscriptions.json", StringComparison.Ordinal)
                && long.TryParse(route.Split('/')[1], out var customerId):
                lock (_sync)
                {
                    var visible = LoseSubscriptionWriteResponse && !_subscriptionsRevealed ? [] : _subscriptions
                        .Where(x => x.Customer.Id == customerId).Select(subscription => new { subscription }).ToArray();
                    return Json(visible);
                }
            default:
                throw new InvalidOperationException("Unexpected Maxio request.");
        }
    }

    private static HttpResponseMessage Json<T>(T body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body, options: WireJson) };

    private sealed record Product(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit,
        DateTimeOffset? ArchivedAt, bool RequireCreditCard);
    private sealed record Customer(long Id, string Reference);
    private sealed record Subscription(long Id, Product Product, Customer Customer, string Reference, string State,
        long ProductPriceInCents, string Currency);
}
