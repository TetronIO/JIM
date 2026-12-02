// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JIM.Connectors.Http;
using JIM.Utilities;
using Serilog;

namespace JIM.Connectors.Graph;

/// <summary>
/// Sends Microsoft Graph requests for one Connected System: authenticated, paced, retried, and marked low priority so
/// that under pressure Graph throttles JIM before the tenant's interactive applications.
/// </summary>
/// <remarks>
/// No Graph SDK is involved: this is <see cref="HttpClient"/> plus <c>System.Text.Json</c>, as for the SCIM Connector.
/// One instance serves a whole run and is disposed with it.
/// </remarks>
internal sealed class GraphHttpClient : IDisposable
{
    private const string JsonMediaType = "application/json";

    /// <summary>The longest Graph error message repeated in an exception, so an unexpected body cannot flood an Activity.</summary>
    private const int MaximumErrorMessageLength = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly GraphCloud _cloud;
    private readonly IHttpAuthenticationStrategy _authentication;
    private readonly HttpRetryPolicy _retryPolicy;
    private readonly GraphRequestPacer _pacer;
    private readonly ILogger _logger;
    private readonly IDisposable? _ownedCredential;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<Exception, Exception?>? _describeCertificateFailure;

    /// <param name="httpClient">Configured with the Connector's timeout, TLS policy and certificate validation; owned and disposed by this client.</param>
    /// <param name="ownedCredential">Disposed with this client: the certificate a client assertion signs with, where one is used.</param>
    /// <param name="delay">Wait seam, so retry behaviour is testable without real delays.</param>
    /// <param name="utcNow">Clock seam, used to resolve an HTTP-date <c>Retry-After</c>.</param>
    /// <param name="describeCertificateFailure">
    /// Turns a failure caused by a refused server certificate into the exception that shows it to the administrator,
    /// or null where the certificate turns out not to be the problem. Asked only about TLS trust failures.
    /// </param>
    public GraphHttpClient(
        HttpClient httpClient,
        GraphCloud cloud,
        IHttpAuthenticationStrategy authentication,
        HttpRetryPolicy retryPolicy,
        GraphRequestPacer pacer,
        ILogger logger,
        IDisposable? ownedCredential = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<Exception, Exception?>? describeCertificateFailure = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(cloud);
        ArgumentNullException.ThrowIfNull(authentication);
        ArgumentNullException.ThrowIfNull(retryPolicy);
        ArgumentNullException.ThrowIfNull(pacer);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClient = httpClient;
        _cloud = cloud;
        _authentication = authentication;
        _retryPolicy = retryPolicy;
        _pacer = pacer;
        _logger = logger;
        _ownedCredential = ownedCredential;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, token));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _describeCertificateFailure = describeCertificateFailure;
    }

    /// <summary>
    /// How often, and for how long in all, Graph has made this client wait: each retry after a 429 or a <c>Retry-After</c>,
    /// for single requests and batched ones alike (#1468). Spacing writes through the pacer is JIM's own pacing and is not
    /// counted. The Connector hands JIM what is new after each call.
    /// </summary>
    public HttpThrottleTally Throttling { get; } = new();

    /// <summary>The cloud this client sends to, whose Graph host a reference URL must name.</summary>
    public GraphCloud Cloud => _cloud;

    /// <summary>Waits as the client waits between retries, so a caller's own waiting is replaced in tests along with it.</summary>
    public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken) => _delay(duration, cancellationToken);

    /// <summary>
    /// Sends a request, retrying transient failures and throttling per the policy. The returned response is successful;
    /// anything else has already become a <see cref="GraphRequestException"/>.
    /// </summary>
    /// <param name="pathOrUrl">
    /// A path relative to the cloud's v1.0 endpoint (<c>users?$select=id</c>), or an absolute URL Graph returned, such
    /// as an <c>@odata.nextLink</c>. An absolute URL must be on this cloud's Graph host over HTTPS.
    /// </param>
    /// <exception cref="GraphRequestException">The request failed and is not retryable, or retries are spent.</exception>
    /// <exception cref="HttpAuthenticationException">No access token could be acquired.</exception>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathOrUrl, object? body, GraphRequestOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrUrl);
        options ??= GraphRequestOptions.Default;

        var requestUri = ResolveRequestUri(pathOrUrl);
        var writes = options.Writes ?? (method == HttpMethod.Get ? 0 : 1);
        var attempt = 0;
        var credentialAlreadyRefreshed = false;

        while (true)
        {
            attempt++;
            await _pacer.WaitForWriteSlotsAsync(writes, cancellationToken);

            // A fresh message per attempt: a sent message cannot be reused, and re-applying authentication is what
            // lets a refreshed token take effect on the retry.
            using var request = BuildRequest(method, requestUri, body, options);
            await ApplyAuthenticationAsync(request, cancellationToken);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
            {
                // Cancellation is not retryable, so the policy declines it and the original exception propagates.
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfCertificateRefused(ex);

                var exceptionDecision = _retryPolicy.EvaluateException(ex, attempt);
                if (!exceptionDecision.ShouldRetry)
                    throw new GraphRequestException(
                        $"The Microsoft Graph request to {LogSanitiser.Sanitise(requestUri.AbsolutePath)} failed: {exceptionDecision.Reason}",
                        HttpStatusCode.ServiceUnavailable, innerException: ex);

                _logger.Warning(ex, "Microsoft Graph request attempt {Attempt} failed. {Reason} Waiting {DelayMs}ms",
                    attempt, exceptionDecision.Reason, exceptionDecision.Delay.TotalMilliseconds);
                await _delay(exceptionDecision.Delay, cancellationToken);
                continue;
            }

            _pacer.ObserveThrottleLimitPercentage(ReadThrottleLimitPercentage(response));

            if (response.IsSuccessStatusCode)
                return response;

            // A 401 can mean a token was revoked ahead of its advertised expiry, so discard it and try once more.
            // Only once: a refused credential must not loop.
            if (response.StatusCode == HttpStatusCode.Unauthorized && !credentialAlreadyRefreshed)
            {
                credentialAlreadyRefreshed = true;
                response.Dispose();
                _logger.Warning("Microsoft Graph rejected the access token (401). Acquiring a new one and retrying once.");
                _authentication.InvalidateCachedCredentials();
                continue;
            }

            var decision = _retryPolicy.EvaluateResponse(response, attempt, _utcNow());
            if (!decision.ShouldRetry)
            {
                var exception = await BuildRequestExceptionAsync(method, requestUri, response, decision.Reason, cancellationToken);
                response.Dispose();
                throw exception;
            }

            _logger.Warning("Microsoft Graph request attempt {Attempt} returned HTTP {StatusCode}. {Reason} Waiting {DelayMs}ms",
                attempt, (int)response.StatusCode, decision.Reason, decision.Delay.TotalMilliseconds);

            // Graph asking JIM to slow down is throttling; a transient failure retried on JIM's own back-off is not.
            if (response.StatusCode == HttpStatusCode.TooManyRequests || response.Headers.RetryAfter != null)
                Throttling.Record(decision.Delay);

            response.Dispose();
            await _delay(decision.Delay, cancellationToken);
        }
    }

    /// <summary>
    /// Sends a request and reads the JSON body Graph answers with. A response with no body reads as the type's default.
    /// </summary>
    /// <exception cref="GraphRequestException">The request failed, or the body is not the JSON expected.</exception>
    public async Task<T?> SendJsonAsync<T>(HttpMethod method, string pathOrUrl, object? body, GraphRequestOptions? options, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(method, pathOrUrl, body, options, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return default;

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
            return default;

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new GraphRequestException("Microsoft Graph returned a successful response whose body could not be read as the JSON expected.", response.StatusCode, innerException: ex);
        }
    }

    /// <summary>The most requests one <c>$batch</c> may carry.</summary>
    public const int MaximumBatchSize = 20;

    /// <summary>
    /// Sends up to <see cref="MaximumBatchSize"/> requests in one <c>$batch</c> call and returns each one's answer, in
    /// the order the requests were given. Graph answers each request separately: one that is throttled or briefly
    /// unavailable is retried on its own, per the retry policy, and one Graph gave no answer for is a failure, never
    /// assumed applied. A failed answer is returned rather than thrown, so the caller can attribute it to its object.
    /// </summary>
    /// <exception cref="GraphRequestException">The batch call itself failed.</exception>
    public async Task<IReadOnlyList<GraphBatchResponse>> SendBatchAsync(IReadOnlyList<GraphBatchRequest> requests, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count > MaximumBatchSize)
            throw new ArgumentException($"A $batch carries at most {MaximumBatchSize} requests; {requests.Count} were given.", nameof(requests));

        var results = new GraphBatchResponse[requests.Count];
        var pending = Enumerable.Range(0, requests.Count).ToList();
        var attempt = 0;

        while (pending.Count > 0)
        {
            attempt++;
            var body = new { requests = pending.Select(i => BatchItem(i, requests[i])).ToList() };
            var writes = pending.Count(i => requests[i].Method != HttpMethod.Get);
            var envelope = await SendJsonAsync<GraphBatchEnvelope>(HttpMethod.Post, "$batch", body, new GraphRequestOptions { Writes = writes }, cancellationToken);
            var answers = (envelope?.Responses ?? [])
                .Where(a => a.Id != null)
                .GroupBy(a => a.Id!)
                .ToDictionary(g => g.Key, g => g.First());

            var retry = new List<int>();
            var wait = TimeSpan.Zero;
            var throttled = false;
            foreach (var index in pending)
            {
                if (!answers.TryGetValue(BatchId(index), out var answer))
                {
                    results[index] = new GraphBatchResponse(0, null, "Microsoft Graph returned no answer for this request in the batch, so it is treated as failed.");
                    continue;
                }

                if (answer.Status == (int)HttpStatusCode.TooManyRequests
                    || answer.Headers?.Any(h => string.Equals(h.Key, "Retry-After", StringComparison.OrdinalIgnoreCase)) == true)
                    throttled = true;

                var response = new GraphBatchResponse(answer.Status, answer.Body);
                if (!response.IsSuccess && ShouldRetry(answer, attempt, out var delay))
                {
                    retry.Add(index);
                    wait = delay > wait ? delay : wait;
                    continue;
                }

                results[index] = response;
            }

            pending = retry;
            if (pending.Count == 0)
                break;

            _logger.Warning("Microsoft Graph batch attempt {Attempt}: {Count} request(s) throttled or unavailable. Retrying them in {DelayMs}ms",
                attempt, pending.Count, wait.TotalMilliseconds);

            // One wait covers every request retried in this round; it counts as throttling when Graph asked for it.
            if (throttled)
                Throttling.Record(wait);
            await _delay(wait, cancellationToken);
        }

        return results;
    }

    private bool ShouldRetry(GraphBatchAnswer answer, int attempt, out TimeSpan delay)
    {
        // The policy reads status and Retry-After from a response, so the answer is presented as one.
        using var response = new HttpResponseMessage((HttpStatusCode)answer.Status);
        var retryAfter = answer.Headers?.FirstOrDefault(h => string.Equals(h.Key, "Retry-After", StringComparison.OrdinalIgnoreCase)).Value;
        if (!string.IsNullOrEmpty(retryAfter))
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);

        var decision = _retryPolicy.EvaluateResponse(response, attempt, _utcNow());
        delay = decision.Delay;
        return decision.ShouldRetry;
    }

    private static string BatchId(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, object> BatchItem(int index, GraphBatchRequest request)
    {
        var headers = new Dictionary<string, string> { ["x-ms-throttle-priority"] = "Low" };
        var item = new Dictionary<string, object>
        {
            ["id"] = BatchId(index),
            ["method"] = request.Method.Method,
            ["url"] = request.Url,
            ["headers"] = headers
        };

        if (request.Body != null)
        {
            headers["Content-Type"] = JsonMediaType;
            item["body"] = request.Body;
        }

        return item;
    }

    /// <summary>
    /// The access token requests are sent with, acquiring one if none is cached. For reading the token's own claims
    /// (which permissions it grants); it is never logged.
    /// </summary>
    /// <exception cref="HttpAuthenticationException">No access token could be acquired.</exception>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        using var probe = new HttpRequestMessage(HttpMethod.Get, _cloud.ApiBaseUrl);
        await ApplyAuthenticationAsync(probe, cancellationToken);
        return probe.Headers.Authorization?.Parameter
               ?? throw new HttpAuthenticationException("No access token was issued.");
    }

    /// <summary>Applies the access token, acquiring one first where needed: the first contact with Entra ID's token service.</summary>
    private async Task ApplyAuthenticationAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            await _authentication.ApplyAsync(request, cancellationToken);
        }
        catch (HttpAuthenticationException ex)
        {
            ThrowIfCertificateRefused(ex);
            throw;
        }
    }

    /// <summary>
    /// Replaces a failure caused by a refused server certificate with one that shows the certificate, so the
    /// administrator can trust it rather than reading a transport error indistinguishable from a firewall.
    /// </summary>
    private void ThrowIfCertificateRefused(Exception failure)
    {
        if (_describeCertificateFailure != null && TlsTrustFailure.IsTlsTrustFailure(failure) && _describeCertificateFailure(failure) is { } rejection)
            throw rejection;
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _ownedCredential?.Dispose();
    }

    /// <summary>
    /// The access token travels with every request, so an absolute URL is only followed when it is on this cloud's Graph
    /// host over HTTPS. Graph's own paging links always are; anything else is refused before a byte is sent.
    /// </summary>
    private Uri ResolveRequestUri(string pathOrUrl)
    {
        if (!Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var absolute))
            return new Uri(_cloud.ApiBaseUrl, pathOrUrl.TrimStart('/'));

        if (absolute.Scheme == Uri.UriSchemeHttps && string.Equals(absolute.Host, _cloud.GraphHost.Host, StringComparison.OrdinalIgnoreCase) && absolute.IsDefaultPort)
            return absolute;

        throw new GraphRequestException(
            $"Refused to follow a link to {LogSanitiser.Sanitise(absolute.GetLeftPart(UriPartial.Authority))}, which is not Microsoft Graph for the {_cloud.Name} cloud.",
            HttpStatusCode.BadRequest);
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, Uri requestUri, object? body, GraphRequestOptions options)
    {
        var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));

        // Under pressure Graph throttles low-priority requests first. JIM's work is background work, so it yields to
        // the tenant's interactive applications. The header changes no limit.
        request.Headers.Add("x-ms-throttle-priority", "Low");

        // random-id: a correlation id for support, not a row id; Graph echoes it in its logs.
        request.Headers.Add("client-request-id", Guid.NewGuid().ToString());

        if (options.EventualConsistency)
            request.Headers.Add("ConsistencyLevel", "eventual");

        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, JsonMediaType);

        return request;
    }

    private static double? ReadThrottleLimitPercentage(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("x-ms-throttle-limit-percentage", out var values))
            return null;

        return double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var percentage)
            ? percentage
            : null;
    }

    private async Task<GraphRequestException> BuildRequestExceptionAsync(
        HttpMethod method,
        Uri requestUri,
        HttpResponseMessage response,
        string reason,
        CancellationToken cancellationToken)
    {
        var (code, message) = await TryReadGraphErrorAsync(response, cancellationToken);
        var requestId = response.Headers.TryGetValues("request-id", out var ids) ? ids.FirstOrDefault() : null;
        var path = LogSanitiser.Sanitise(requestUri.AbsolutePath);

        var text = code != null
            ? $"Microsoft Graph refused {method} {path} with HTTP {(int)response.StatusCode} ({code}): {message}"
            : $"Microsoft Graph refused {method} {path} with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {reason}";

        return new GraphRequestException(text, response.StatusCode, code, requestId);
    }

    /// <summary>
    /// Reads Graph's error body (<c>{"error":{"code","message"}}</c>), returning nulls when the response is not one:
    /// gateways and proxies in front of Graph answer with HTML or plain text, and that must not mask the status.
    /// </summary>
    private static async Task<(string? Code, string? Message)> TryReadGraphErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
                return (null, null);

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object
                || !error.TryGetProperty("code", out var codeElement)
                || codeElement.ValueKind != JsonValueKind.String)
                return (null, null);

            var message = error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString()
                : null;
            if (message is { Length: > MaximumErrorMessageLength })
                message = message[..MaximumErrorMessageLength] + "...";

            return (codeElement.GetString(), message);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
