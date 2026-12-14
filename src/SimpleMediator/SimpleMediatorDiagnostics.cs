#if !NETSTANDARD2_0
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
#endif

namespace SimpleMediator;

/// <summary>
/// Built-in observability names and helpers for OpenTelemetry tracing and metrics.
/// </summary>
public static class SimpleMediatorDiagnostics
{
    /// <summary>
    /// The name of the <c>ActivitySource</c> emitted by SimpleMediator when
    /// <see cref="SimpleMediatorOptions.EnableTelemetry"/> is enabled (<c>"SimpleMediator"</c>).
    /// </summary>
    public const string ActivitySourceName = "SimpleMediator";

    /// <summary>
    /// The name of the <c>Meter</c> emitted by SimpleMediator when
    /// <see cref="SimpleMediatorOptions.EnableTelemetry"/> is enabled (<c>"SimpleMediator"</c>).
    /// </summary>
    public const string MeterName = "SimpleMediator";

#if !NETSTANDARD2_0
    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    internal static readonly Meter Meter = new(MeterName);

    internal static readonly Histogram<double> RequestDuration =
        Meter.CreateHistogram<double>(
            "mediator.request.duration",
            unit: "ms",
            description: "Duration of mediator request handling in milliseconds.");

    internal static readonly Histogram<double> NotificationDuration =
        Meter.CreateHistogram<double>(
            "mediator.notification.duration",
            unit: "ms",
            description: "Duration of mediator notification publishing in milliseconds.");

    internal static readonly Histogram<double> StreamDuration =
        Meter.CreateHistogram<double>(
            "mediator.stream.duration",
            unit: "ms",
            description: "Duration of mediator stream request enumeration in milliseconds.");

    internal static bool HasTelemetryListeners()
        => ActivitySource.HasListeners() || RequestDuration.Enabled || NotificationDuration.Enabled || StreamDuration.Enabled;

    private static readonly KeyValuePair<string, object?> StatusOkTag = new("mediator.status", "ok");
    private static readonly KeyValuePair<string, object?> StatusCanceledTag = new("mediator.status", "canceled");
    private static readonly KeyValuePair<string, object?> StatusErrorTag = new("mediator.status", "error");

    private static class TelemetryMetadata<T>
    {
        public static readonly string Name = typeof(T).Name;
        public static readonly string? FullName = typeof(T).FullName;
        public static readonly KeyValuePair<string, object?> RequestTypeTag = new("mediator.request.type", FullName);
        public static readonly KeyValuePair<string, object?> NotificationTypeTag = new("mediator.notification.type", FullName);
    }

    internal static async Task<TResponse> TraceRequestAsync<TRequest, TResponse>(Func<Task<TResponse>> execute)
    {
        using var activity = ActivitySource.StartActivity(TelemetryMetadata<TRequest>.Name, ActivityKind.Internal);
        activity?.SetTag("mediator.request.type", TelemetryMetadata<TRequest>.FullName);
        var startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            var result = await execute().ConfigureAwait(false);
            activity?.SetStatus(ActivityStatusCode.Ok);
            if (RequestDuration.Enabled)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                RequestDuration.Record(
                    elapsedMs,
                    TelemetryMetadata<TRequest>.RequestTypeTag,
                    StatusOkTag);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Canceled");
            if (RequestDuration.Enabled)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                RequestDuration.Record(
                    elapsedMs,
                    TelemetryMetadata<TRequest>.RequestTypeTag,
                    StatusCanceledTag);
            }

            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            if (RequestDuration.Enabled)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                RequestDuration.Record(
                    elapsedMs,
                    TelemetryMetadata<TRequest>.RequestTypeTag,
                    StatusErrorTag,
                    new KeyValuePair<string, object?>("error.type", ex.GetType().FullName));
            }

            throw;
        }
    }

    internal static async Task TraceNotificationAsync<TNotification>(Func<Task> execute)
    {
        using var activity = ActivitySource.StartActivity(TelemetryMetadata<TNotification>.Name, ActivityKind.Internal);
        activity?.SetTag("mediator.notification.type", TelemetryMetadata<TNotification>.FullName);
        var startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await execute().ConfigureAwait(false);
            activity?.SetStatus(ActivityStatusCode.Ok);
            if (NotificationDuration.Enabled)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                NotificationDuration.Record(
                    elapsedMs,
                    TelemetryMetadata<TNotification>.NotificationTypeTag,
                    StatusOkTag);
            }
        }
        catch (OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Canceled");
            if (NotificationDuration.Enabled)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                NotificationDuration.Record(
                    elapsedMs,
                    TelemetryMetadata<TNotification>.NotificationTypeTag,
                    StatusCanceledTag);
            }

            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            if (NotificationDuration.Enabled)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                NotificationDuration.Record(
                    elapsedMs,
                    TelemetryMetadata<TNotification>.NotificationTypeTag,
                    StatusErrorTag,
                    new KeyValuePair<string, object?>("error.type", ex.GetType().FullName));
            }

            throw;
        }
    }

    internal static async IAsyncEnumerable<TResponse> TraceStreamAsync<TRequest, TResponse>(
        Func<CancellationToken, IAsyncEnumerable<TResponse>> execute,
        CancellationToken createStreamToken,
        [EnumeratorCancellation] CancellationToken enumeratorToken = default)
    {
        using var activity = ActivitySource.StartActivity(TelemetryMetadata<TRequest>.Name, ActivityKind.Internal);
        activity?.SetTag("mediator.request.type", TelemetryMetadata<TRequest>.FullName);
        var startTimestamp = Stopwatch.GetTimestamp();

        var (effectiveToken, linkedCts) = CombineTokens(createStreamToken, enumeratorToken);
        var completed = false;
        var failed = false;

        try
        {
            IAsyncEnumerable<TResponse> stream;
            try
            {
                stream = execute(effectiveToken);
            }
            catch (OperationCanceledException)
            {
                failed = true;
                RecordStreamCanceled<TRequest>(activity, startTimestamp);
                throw;
            }
            catch (Exception ex)
            {
                failed = true;
                RecordStreamError<TRequest>(activity, startTimestamp, ex);
                throw;
            }

            // Get the enumerator outside the try-catch that contains yield return,
            // so we can handle GetAsyncEnumerator exceptions properly.
            IAsyncEnumerator<TResponse> enumerator;
            try
            {
                enumerator = stream.GetAsyncEnumerator(effectiveToken);
            }
            catch (OperationCanceledException)
            {
                failed = true;
                RecordStreamCanceled<TRequest>(activity, startTimestamp);
                throw;
            }
            catch (Exception enumeratorEx)
            {
                failed = true;
                RecordStreamError<TRequest>(activity, startTimestamp, enumeratorEx);
                throw;
            }

            // This try-finale allows yield return (no catch block).
            try
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        failed = true;
                        RecordStreamCanceled<TRequest>(activity, startTimestamp);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        RecordStreamError<TRequest>(activity, startTimestamp, ex);
                        throw;
                    }

                    if (!hasNext)
                    {
                        completed = true;
                        break;
                    }

                    yield return enumerator.Current;
                }
            }
            finally
            {
                var disposedCleanly = false;
                try
                {
                    await DisposeEnumeratorAsync<TRequest, TResponse>(
                        enumerator,
                        activity,
                        startTimestamp,
                        failed).ConfigureAwait(false);
                    disposedCleanly = true;
                }
                finally
                {
                    if (!disposedCleanly)
                    {
                        failed = true;
                    }
                }
            }
        }
        finally
        {
            linkedCts?.Dispose();
            if (!failed)
            {
                activity?.SetStatus(ActivityStatusCode.Ok);
                if (StreamDuration.Enabled)
                {
                    var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                    StreamDuration.Record(
                        elapsedMs,
                        TelemetryMetadata<TRequest>.RequestTypeTag,
                        completed ? StatusOkTag : StatusCanceledTag);
                }
            }
        }
    }

    internal static (CancellationToken Token, CancellationTokenSource? LinkedCts) CombineTokens(
        CancellationToken first,
        CancellationToken second)
    {
        if (!second.CanBeCanceled || second.Equals(first))
        {
            return (first, null);
        }

        if (!first.CanBeCanceled)
        {
            return (second, null);
        }

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(first, second);
        return (linkedCts.Token, linkedCts);
    }

    private static async ValueTask DisposeEnumeratorAsync<TRequest, TResponse>(
        IAsyncEnumerator<TResponse> enumerator,
        Activity? activity,
        long startTimestamp,
        bool alreadyFailed)
    {
        try
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!alreadyFailed)
            {
                RecordStreamCanceled<TRequest>(activity, startTimestamp);
            }

            throw;
        }
        catch (Exception disposeEx)
        {
            if (!alreadyFailed)
            {
                RecordStreamError<TRequest>(activity, startTimestamp, disposeEx);
            }

            throw;
        }
    }

    private static void RecordStreamCanceled<TRequest>(Activity? activity, long startTimestamp)
    {
        activity?.SetStatus(ActivityStatusCode.Error, "Canceled");
        if (StreamDuration.Enabled)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            StreamDuration.Record(
                elapsedMs,
                TelemetryMetadata<TRequest>.RequestTypeTag,
                StatusCanceledTag);
        }
    }

    private static void RecordStreamError<TRequest>(Activity? activity, long startTimestamp, Exception ex)
    {
        activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
        if (StreamDuration.Enabled)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            StreamDuration.Record(
                elapsedMs,
                TelemetryMetadata<TRequest>.RequestTypeTag,
                StatusErrorTag,
                new KeyValuePair<string, object?>("error.type", ex.GetType().FullName));
        }
    }
#endif
}
