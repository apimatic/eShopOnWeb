using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Core.Request;
using MaxioAdvancedBilling.Core.Response;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.ApiExports;

namespace MaxioAdvancedBilling.Api;

public sealed class ApiExports
{
    private readonly RawClient _rawClient;
    private readonly Server _server;
    private readonly AuthSchemes _auth;

    internal ApiExports(RawClient rawClient, Server server, AuthSchemes auth)
    {
        _rawClient = rawClient;
        _server = server;
        _auth = auth;
    }

    /// <summary>
    /// Create Invoices Export
    /// </summary>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="BatchJobResponse"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ExportInvoicesError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Creates an invoices export and returns a batch job object.
    /// </remarks>
    public Task<BatchJobResponse> ExportInvoices(RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/invoices.json"),
            [],
            [],
            [new HeaderParam("Idempotency-Key", Guid.NewGuid())],
            HttpMethod.Post,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ExportInvoicesError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Create Invoices Export
    /// </summary>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="BatchJobResponse"/> of <see cref="ExportInvoicesError"/> instance.</returns>
    /// <remarks>
    /// Creates an invoices export and returns a batch job object.
    /// </remarks>
    public Task<ApiResult<BatchJobResponse, ExportInvoicesError>> ExportInvoicesAsResult(RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/invoices.json"),
            [],
            [],
            [new HeaderParam("Idempotency-Key", Guid.NewGuid())],
            HttpMethod.Post,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ExportInvoicesError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Create Proforma Invoices Export
    /// </summary>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="BatchJobResponse"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ExportProformaInvoicesError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Creates a proforma invoices export and returns a batch job object. Proforma invoices are only available on Relationship Invoicing sites.
    /// </remarks>
    public Task<BatchJobResponse> ExportProformaInvoices(RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/proforma_invoices.json"),
            [],
            [],
            [new HeaderParam("Idempotency-Key", Guid.NewGuid())],
            HttpMethod.Post,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ExportProformaInvoicesError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Create Proforma Invoices Export
    /// </summary>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="BatchJobResponse"/> of <see cref="ExportProformaInvoicesError"/> instance.</returns>
    /// <remarks>
    /// Creates a proforma invoices export and returns a batch job object. Proforma invoices are only available on Relationship Invoicing sites.
    /// </remarks>
    public Task<ApiResult<BatchJobResponse, ExportProformaInvoicesError>> ExportProformaInvoicesAsResult(RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/proforma_invoices.json"),
            [],
            [],
            [new HeaderParam("Idempotency-Key", Guid.NewGuid())],
            HttpMethod.Post,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ExportProformaInvoicesError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Create Subscriptions Export
    /// </summary>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="BatchJobResponse"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ExportSubscriptionsError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Creates a subscriptions export and returns a batch job object.
    /// </remarks>
    public Task<BatchJobResponse> ExportSubscriptions(RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/subscriptions.json"),
            [],
            [],
            [new HeaderParam("Idempotency-Key", Guid.NewGuid())],
            HttpMethod.Post,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ExportSubscriptionsError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Create Subscriptions Export
    /// </summary>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="BatchJobResponse"/> of <see cref="ExportSubscriptionsError"/> instance.</returns>
    /// <remarks>
    /// Creates a subscriptions export and returns a batch job object.
    /// </remarks>
    public Task<ApiResult<BatchJobResponse, ExportSubscriptionsError>> ExportSubscriptionsAsResult(RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/subscriptions.json"),
            [],
            [],
            [new HeaderParam("Idempotency-Key", Guid.NewGuid())],
            HttpMethod.Post,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ExportSubscriptionsError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// List Exported Invoices
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="IReadOnlyList{T}"/> of <see cref="Invoice"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ListExportedInvoicesError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Lists exported invoices for a provided <c>batch_id</c>. Use pagination to control responses returned from the server.
    /// <para>
    /// Example: <c>GET https://{subdomain}.chargify.com/api_exports/invoices/123/rows?per_page=10000&amp;page=1</c>.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<Invoice>> ListExportedInvoices(ListExportedInvoicesRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/invoices/{batch_id}/rows.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [new Param("per_page", request.PerPage), new Param("page", request.Page)],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<IReadOnlyList<Invoice>>(),
            ListExportedInvoicesError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// List Exported Invoices
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="IReadOnlyList{T}"/> of <see cref="Invoice"/> of <see cref="ListExportedInvoicesError"/> instance.</returns>
    /// <remarks>
    /// Lists exported invoices for a provided <c>batch_id</c>. Use pagination to control responses returned from the server.
    /// <para>
    /// Example: <c>GET https://{subdomain}.chargify.com/api_exports/invoices/123/rows?per_page=10000&amp;page=1</c>.
    /// </para>
    /// </remarks>
    public Task<ApiResult<IReadOnlyList<Invoice>, ListExportedInvoicesError>> ListExportedInvoicesAsResult(ListExportedInvoicesRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/invoices/{batch_id}/rows.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [new Param("per_page", request.PerPage), new Param("page", request.Page)],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<IReadOnlyList<Invoice>>(),
            ListExportedInvoicesError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// List Exported Proforma Invoices
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="IReadOnlyList{T}"/> of <see cref="ProformaInvoice"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ListExportedProformaInvoicesError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Lists exported proforma invoices for a provided <c>batch_id</c>. Use pagination to control responses returned from the server.
    /// <para>
    /// Example: <c>GET https://{subdomain}.chargify.com/api_exports/proforma_invoices/123/rows?per_page=10000&amp;page=1</c>.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<ProformaInvoice>> ListExportedProformaInvoices(ListExportedProformaInvoicesRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/proforma_invoices/{batch_id}/rows.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [new Param("per_page", request.PerPage), new Param("page", request.Page)],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<IReadOnlyList<ProformaInvoice>>(),
            ListExportedProformaInvoicesError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// List Exported Proforma Invoices
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="IReadOnlyList{T}"/> of <see cref="ProformaInvoice"/> of <see cref="ListExportedProformaInvoicesError"/> instance.</returns>
    /// <remarks>
    /// Lists exported proforma invoices for a provided <c>batch_id</c>. Use pagination to control responses returned from the server.
    /// <para>
    /// Example: <c>GET https://{subdomain}.chargify.com/api_exports/proforma_invoices/123/rows?per_page=10000&amp;page=1</c>.
    /// </para>
    /// </remarks>
    public Task<ApiResult<IReadOnlyList<ProformaInvoice>, ListExportedProformaInvoicesError>> ListExportedProformaInvoicesAsResult(ListExportedProformaInvoicesRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/proforma_invoices/{batch_id}/rows.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [new Param("per_page", request.PerPage), new Param("page", request.Page)],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<IReadOnlyList<ProformaInvoice>>(),
            ListExportedProformaInvoicesError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// List Exported Subscriptions
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="IReadOnlyList{T}"/> of <see cref="Subscription"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ListExportedSubscriptionsError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Lists exported subscriptions for a provided <c>batch_id</c>. Use pagination to control responses returned from the server.
    /// <para>
    /// Example: <c>GET https://{subdomain}.chargify.com/api_exports/subscriptions/123/rows?per_page=200&amp;page=1</c>.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<Subscription>> ListExportedSubscriptions(ListExportedSubscriptionsRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/subscriptions/{batch_id}/rows.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [new Param("per_page", request.PerPage), new Param("page", request.Page)],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<IReadOnlyList<Subscription>>(),
            ListExportedSubscriptionsError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// List Exported Subscriptions
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="IReadOnlyList{T}"/> of <see cref="Subscription"/> of <see cref="ListExportedSubscriptionsError"/> instance.</returns>
    /// <remarks>
    /// Lists exported subscriptions for a provided <c>batch_id</c>. Use pagination to control responses returned from the server.
    /// <para>
    /// Example: <c>GET https://{subdomain}.chargify.com/api_exports/subscriptions/123/rows?per_page=200&amp;page=1</c>.
    /// </para>
    /// </remarks>
    public Task<ApiResult<IReadOnlyList<Subscription>, ListExportedSubscriptionsError>> ListExportedSubscriptionsAsResult(ListExportedSubscriptionsRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/subscriptions/{batch_id}/rows.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [new Param("per_page", request.PerPage), new Param("page", request.Page)],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<IReadOnlyList<Subscription>>(),
            ListExportedSubscriptionsError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Read Invoices Export
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="BatchJobResponse"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ReadInvoicesExportError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Returns a batch job object for an invoices export.
    /// </remarks>
    public Task<BatchJobResponse> ReadInvoicesExport(ReadInvoicesExportRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/invoices/{batch_id}.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ReadInvoicesExportError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Read Invoices Export
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="BatchJobResponse"/> of <see cref="ReadInvoicesExportError"/> instance.</returns>
    /// <remarks>
    /// Returns a batch job object for an invoices export.
    /// </remarks>
    public Task<ApiResult<BatchJobResponse, ReadInvoicesExportError>> ReadInvoicesExportAsResult(ReadInvoicesExportRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/invoices/{batch_id}.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ReadInvoicesExportError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Read Proforma Invoices Export
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="BatchJobResponse"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ReadProformaInvoicesExportError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Returns a batch job object for a proforma invoices export. Proforma invoices are only available on Relationship Invoicing sites.
    /// </remarks>
    public Task<BatchJobResponse> ReadProformaInvoicesExport(ReadProformaInvoicesExportRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/proforma_invoices/{batch_id}.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ReadProformaInvoicesExportError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Read Proforma Invoices Export
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="BatchJobResponse"/> of <see cref="ReadProformaInvoicesExportError"/> instance.</returns>
    /// <remarks>
    /// Returns a batch job object for a proforma invoices export. Proforma invoices are only available on Relationship Invoicing sites.
    /// </remarks>
    public Task<ApiResult<BatchJobResponse, ReadProformaInvoicesExportError>> ReadProformaInvoicesExportAsResult(ReadProformaInvoicesExportRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/proforma_invoices/{batch_id}.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ReadProformaInvoicesExportError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Read Subscriptions Export
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="BatchJobResponse"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ReadSubscriptionsExportError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Returns a batch job object for a subscriptions export.
    /// </remarks>
    public Task<BatchJobResponse> ReadSubscriptionsExport(ReadSubscriptionsExportRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/api_exports/subscriptions/{batch_id}.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ReadSubscriptionsExportError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Read Subscriptions Export
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="BatchJobResponse"/> of <see cref="ReadSubscriptionsExportError"/> instance.</returns>
    /// <remarks>
    /// Returns a batch job object for a subscriptions export.
    /// </remarks>
    public Task<ApiResult<BatchJobResponse, ReadSubscriptionsExportError>> ReadSubscriptionsExportAsResult(ReadSubscriptionsExportRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/api_exports/subscriptions/{batch_id}.json"),
            [new TemplateParam("batch_id", request.BatchId)],
            [],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<BatchJobResponse>(),
            ReadSubscriptionsExportError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);
}
