namespace WhiteListApi.Services;

using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using WhiteListApi.Configuration;
using WhiteListApi.Core;

public sealed class MfApiProxyService(
    IHttpClientFactory httpClientFactory,
    IMfApiRequestBudget requestBudget,
    IAuditLogSink auditLog,
    MfApiProxyOptions options,
    TimeProvider timeProvider,
    ILogger<MfApiProxyService> logger)
{
    private static readonly TimeZoneInfo PolandTimeZone = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var timeZone)
        ? timeZone
        : TimeZoneInfo.Local;

    public async Task ForwardAsync(
        HttpContext context,
        MfApiOperation operation,
        IReadOnlyList<string> identifiers,
        string? date,
        CancellationToken ct)
    {
        MfApiValidationError? validationError = MfApiInputValidator.Validate(operation, identifiers, date);
        if (validationError is not null)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, validationError.Code, validationError.Message, ct);
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(options.RequestTimeout);
        CancellationToken operationCt = timeoutCts.Token;
        MfApiRequestCategory category = operation == MfApiOperation.StatusByNip
            ? MfApiRequestCategory.Wl2
            : MfApiRequestCategory.Search;
        string relativePath = BuildRelativePath(operation, identifiers, date);
        var downstreamBody = new TrackingWriteStream(context.Response.Body);
        DateOnly serviceDay = requestBudget.GetServiceDay();

        try
        {
            if (!await requestBudget.TryAcquireAsync(category, serviceDay, operationCt))
            {
                await WriteErrorAsync(context, StatusCodes.Status429TooManyRequests, "MF-API-QUOTA",
                    "Dzienny limit wywołań oficjalnego API MF został wyczerpany.", ct);
                EnqueueAudit(operation, identifiers, date, context.Response.StatusCode);
                return;
            }

            HttpClient client = httpClientFactory.CreateClient("MfApi");
            using var request = new HttpRequestMessage(HttpMethod.Get, relativePath);
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, operationCt);

            if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests && category == MfApiRequestCategory.Search)
            {
                try
                {
                    await requestBudget.MarkSearchAndCheckBlockedAsync(serviceDay, operationCt);
                }
                catch (MfApiRequestBudgetUnavailableException ex)
                {
                    logger.LogError(ex, "Nie udało się zapisać blokady search/check po odpowiedzi 429 z API MF.");
                }
            }

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!IsJsonMediaType(mediaType))
            {
                logger.LogWarning("API MF zwróciło nie-JSON dla operacji {Operation} (status {StatusCode}).", operation, (int)response.StatusCode);
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "MF-UPSTREAM-ERROR",
                    "Oficjalne API MF zwróciło odpowiedź w nieobsługiwanym formacie.", ct);
                EnqueueAudit(operation, identifiers, date, context.Response.StatusCode);
                return;
            }

            if (response.Content.Headers.ContentLength is long declaredLength
                && declaredLength > BoundedJsonResponseBody.DefaultMaxBytes)
            {
                throw new MfApiResponseTooLargeException(BoundedJsonResponseBody.DefaultMaxBytes);
            }

            await using Stream contentStream = await response.Content.ReadAsStreamAsync(operationCt);
            using BoundedJsonResponseBody body = await BoundedJsonResponseBody.ReadAsync(
                contentStream,
                response.Content.Headers.ContentEncoding,
                BoundedJsonResponseBody.DefaultMaxBytes,
                operationCt);
            using (body.ParseJsonObjectOrArray()) { }

            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType!.ToString();
            context.Response.ContentLength = body.RawBytes.Length;
            if (response.Content.Headers.ContentEncoding.Count > 0)
                context.Response.Headers.Append("Content-Encoding", string.Join(", ", response.Content.Headers.ContentEncoding));
            await downstreamBody.WriteAsync(body.RawBytes, operationCt);

            EnqueueAudit(operation, identifiers, date, context.Response.StatusCode);
        }
        catch (MfApiRequestBudgetUnavailableException ex)
        {
            logger.LogError(ex, "Współdzielony licznik limitu API MF jest niedostępny dla operacji {Operation}.", operation);
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "MF-QUOTA-UNAVAILABLE",
                "Nie można bezpiecznie wykonać zapytania do oficjalnego API MF.", ct);
            EnqueueAudit(operation, identifiers, date, context.Response.StatusCode);
        }
        catch (Exception ex) when (ex is MfApiResponseTooLargeException or JsonException or InvalidDataException)
        {
            logger.LogWarning(ex, "Odpowiedź API MF jest niepoprawna lub przekracza dozwolony rozmiar dla operacji {Operation}.", operation);
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "MF-UPSTREAM-ERROR",
                "Oficjalne API MF zwróciło niepoprawną lub zbyt dużą odpowiedź.", ct);
            EnqueueAudit(operation, identifiers, date, context.Response.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            EnqueueAudit(operation, identifiers, date, 499);
            throw;
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Przekroczono limit czasu proxy MF dla operacji {Operation}.", operation);
            if (context.Response.HasStarted || downstreamBody.WriteAttempted)
            {
                context.Abort();
            }
            else
            {
                await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout, "MF-TIMEOUT",
                    "Oficjalne API MF nie odpowiedziało w wymaganym czasie.", ct);
            }
            EnqueueAudit(operation, identifiers, date, StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException ex)
        {
            await HandleUpstreamFailureAsync(context, operation, identifiers, date, ex, downstreamBody.WriteAttempted, ct);
        }
        catch (IOException ex)
        {
            await HandleUpstreamFailureAsync(context, operation, identifiers, date, ex, downstreamBody.WriteAttempted, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            await HandleUpstreamFailureAsync(context, operation, identifiers, date, ex, downstreamBody.WriteAttempted, ct);
        }
    }

    private async Task HandleUpstreamFailureAsync(
        HttpContext context,
        MfApiOperation operation,
        IReadOnlyList<string> identifiers,
        string? date,
        Exception exception,
        bool responseWriteAttempted,
        CancellationToken ct)
    {
        logger.LogWarning(exception, "Wywołanie oficjalnego API MF nie powiodło się dla operacji {Operation}.", operation);
        if (context.Response.HasStarted || responseWriteAttempted)
        {
            context.Abort();
        }
        else
        {
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "MF-UPSTREAM-ERROR",
                "Nie udało się połączyć z oficjalnym API MF.", ct);
        }
        EnqueueAudit(operation, identifiers, date, StatusCodes.Status502BadGateway);
    }

    private static bool IsJsonMediaType(string? mediaType)
        => mediaType is not null
            && (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    private void EnqueueAudit(
        MfApiOperation operation,
        IReadOnlyList<string> identifiers,
        string? date,
        int statusCode)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        string auditDate = date ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PolandTimeZone).DateTime)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        auditLog.Enqueue(new AuditLogEntry(
            Guid.NewGuid().ToString("N"),
            now.ToString("o", CultureInfo.InvariantCulture),
            auditDate,
            string.Join(',', identifiers),
            string.Empty,
            string.Empty,
            "MF_PROXY",
            operation.ToString(),
            statusCode));
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string code, string message, CancellationToken ct)
    {
        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new { code, message }, cancellationToken: ct);
    }

    private static string BuildRelativePath(MfApiOperation operation, IReadOnlyList<string> identifiers, string? date)
    {
        string first = Uri.EscapeDataString(identifiers[0]);
        string list = string.Join(',', identifiers.Select(Uri.EscapeDataString));
        string path = operation switch
        {
            MfApiOperation.SearchBankAccount => $"api/search/bank-account/{first}",
            MfApiOperation.SearchBankAccounts => $"api/search/bank-accounts/{list}",
            MfApiOperation.SearchNip => $"api/search/nip/{first}",
            MfApiOperation.SearchNips => $"api/search/nips/{list}",
            MfApiOperation.SearchRegon => $"api/search/regon/{first}",
            MfApiOperation.SearchRegons => $"api/search/regons/{list}",
            MfApiOperation.StatusByNip => $"api2/status/nip/{first}",
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, "Nieobsługiwana metoda API MF.")
        };

        return date is null ? path : $"{path}?date={Uri.EscapeDataString(date)}";
    }

    private sealed class TrackingWriteStream(Stream inner) : Stream
    {
        public bool WriteAttempted { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteAttempted = true;
            inner.Write(buffer, offset, count);
        }
        public override void WriteByte(byte value)
        {
            WriteAttempted = true;
            inner.WriteByte(value);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            WriteAttempted = true;
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteAttempted = true;
            return inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
