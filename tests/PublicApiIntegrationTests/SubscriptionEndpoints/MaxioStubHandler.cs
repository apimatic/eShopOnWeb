using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An <see cref="HttpMessageHandler"/> stub installed over the Maxio SDK's named HttpClient in the test
/// host, so no integration test makes a live Maxio call. It routes each request by method + path and
/// returns canned, sandbox-shaped JSON. A test can override any route (e.g. to force a connection
/// failure) via <see cref="Override"/>.
/// </summary>
public sealed class MaxioStubHandler : HttpMessageHandler
{
    /// <summary>Every request seen, in order (retries would append — writes use MaxRetries = 0).</summary>
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>The buffered body of each request, parallel to <see cref="Requests"/>.</summary>
    public List<string?> Bodies { get; } = new();

    /// <summary>The body of the last CreateSubscription POST, if any.</summary>
    public string? LastCreateSubscriptionBody
    {
        get
        {
            for (var i = Requests.Count - 1; i >= 0; i--)
            {
                if (Requests[i].Method == HttpMethod.Post &&
                    Requests[i].RequestUri!.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.OrdinalIgnoreCase))
                {
                    return Bodies[i];
                }
            }

            return null;
        }
    }

    /// <summary>Optional per-test override: return non-null to answer a request yourself.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    /// <summary>When set, CreateSubscription requests fail with a connection error instead of answering.</summary>
    public bool FailCreateSubscriptionConnection { get; set; }

    /// <summary>When set, FindSubscription (lookup) requests fail with a connection error instead of answering.</summary>
    public bool FailFindSubscriptionConnection { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        // Buffer the body now — it is disposed after the attempt completes.
        Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));

        var overridden = Override?.Invoke(request);
        if (overridden is not null)
        {
            overridden.RequestMessage = request;
            return overridden;
        }

        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var method = request.Method;

        HttpResponseMessage response;
        if (method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.OrdinalIgnoreCase))
        {
            if (FailCreateSubscriptionConnection)
            {
                throw new HttpRequestException("stubbed connection failure on CreateSubscription");
            }
            response = Json(HttpStatusCode.OK, CreateSubscriptionJson);
        }
        else if (method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.OrdinalIgnoreCase))
        {
            response = Json(HttpStatusCode.OK, CreateCustomerJson);
        }
        else if (method == HttpMethod.Get && path.Contains("/customers/lookup.json", StringComparison.OrdinalIgnoreCase))
        {
            // No customer exists yet for a fresh user — absence, not error.
            response = new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"errors":["customer not found"]}""", System.Text.Encoding.UTF8, "application/json")
            };
        }
        else if (method == HttpMethod.Get && path.Contains("/subscriptions/lookup.json", StringComparison.OrdinalIgnoreCase))
        {
            if (FailFindSubscriptionConnection)
            {
                throw new HttpRequestException("stubbed connection failure on FindSubscription");
            }
            response = new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"errors":["subscription not found"]}""", System.Text.Encoding.UTF8, "application/json")
            };
        }
        else if (method == HttpMethod.Get && path.Contains("/products.json", StringComparison.OrdinalIgnoreCase))
        {
            response = Json(HttpStatusCode.OK, ListProductsJson);
        }
        else if (method == HttpMethod.Get && path.Contains("/subscriptions.json", StringComparison.OrdinalIgnoreCase))
        {
            // ListCustomerSubscriptions: /customers/{id}/subscriptions.json
            response = Json(HttpStatusCode.OK, ListCustomerSubscriptionsJson);
        }
        else
        {
            response = new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"errors":["unstubbed route: " + ""]}""", System.Text.Encoding.UTF8, "application/json")
            };
        }

        response.RequestMessage = request;
        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    // Sandbox-shaped canned responses (handles match the seeded catalog; ids are placeholders).

    public const string ListProductsJson = """
    [
      { "product": { "id": 7126957, "handle": "eshop-pro", "name": "Pro Plan", "description": "The Pro plan", "price_in_cents": 29900, "interval": 1, "interval_unit": "month", "require_credit_card": false, "taxable": false, "archived_at": null } },
      { "product": { "id": 7126958, "handle": "basic-plan", "name": "Basic Plan", "description": "The Basic plan", "price_in_cents": 2900, "interval": 1, "interval_unit": "month", "require_credit_card": false, "taxable": false, "archived_at": null } }
    ]
    """;

    public const string CreateCustomerJson = """
    { "customer": { "id": 5551212, "reference": "eshop-user-stub", "email": "demouser@microsoft.com", "first_name": "demouser", "last_name": "eShopWeb", "created_at": "2026-01-01T00:00:00Z" } }
    """;

    public const string CreateSubscriptionJson = """
    { "subscription": { "id": 8812345, "state": "active", "reference": "eshop-sub-stub", "current_period_ends_at": "2026-02-01T00:00:00Z", "next_assessment_at": null, "created_at": "2026-01-01T00:00:00Z", "activated_at": "2026-01-01T00:00:00Z", "product": { "id": 7126957, "handle": "eshop-pro", "name": "Pro Plan", "price_in_cents": 29900, "interval": 1, "interval_unit": "month" } } }
    """;

    public const string ListCustomerSubscriptionsJson = """
    [ { "subscription": { "id": 8812345, "state": "active", "reference": "eshop-sub-stub", "current_period_ends_at": "2026-02-01T00:00:00Z", "next_assessment_at": null, "created_at": "2026-01-01T00:00:00Z", "product": { "id": 7126957, "handle": "eshop-pro", "name": "Pro Plan", "price_in_cents": 29900 } } } ]
    """;
}