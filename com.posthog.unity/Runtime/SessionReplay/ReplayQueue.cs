using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace PostHogUnity.SessionReplay
{
    /// <summary>
    /// Manages the replay event queue with batching and automatic flushing.
    /// Sends snapshot events to the /s/ endpoint (separate from regular events).
    /// </summary>
    class ReplayQueue
    {
        readonly PostHogSessionReplayConfig _config;
        readonly string _apiKey;
        readonly string _host;
        readonly Func<string> _getDistinctId;
        readonly Func<string> _getSessionId;
        readonly Func<List<SnapshotEvent>, bool, Action<bool, int>, IEnumerator> _sendBatch;
        readonly Func<DateTime> _utcNow;
        readonly Func<bool> _isConnected;
        readonly object _lock = new();

        readonly List<SnapshotEvent> _queue = new();
        bool _isRunning;
        bool _isFlushing;
        Coroutine _flushTimerCoroutine;
        MonoBehaviour _coroutineRunner;
        DateTime? _pausedUntil;
        int _retryCount;
        int _adjustedMaxBatchSize = MaxBatchSize;

        const int TimeoutSeconds = 30;
        const int MaxBatchSize = 10; // Snapshots are large, so smaller batches

        public ReplayQueue(
            PostHogSessionReplayConfig config,
            string apiKey,
            string host,
            Func<string> getDistinctId,
            Func<string> getSessionId
        )
        {
            _config = config;
            _apiKey = apiKey;
            _host = host.TrimEnd('/');
            _getDistinctId = getDistinctId;
            _getSessionId = getSessionId;
            _sendBatch = SendBatch;
            _utcNow = () => DateTime.UtcNow;
            _isConnected = () =>
                Application.internetReachability != NetworkReachability.NotReachable;
        }

        internal ReplayQueue(
            PostHogSessionReplayConfig config,
            string apiKey,
            string host,
            Func<string> getDistinctId,
            Func<string> getSessionId,
            Func<List<SnapshotEvent>, bool, Action<bool, int>, IEnumerator> sendBatch,
            Func<DateTime> utcNow,
            Func<bool> isConnected
        )
        {
            _config = config;
            _apiKey = apiKey;
            _host = host.TrimEnd('/');
            _getDistinctId = getDistinctId;
            _getSessionId = getSessionId;
            _sendBatch = sendBatch;
            _utcNow = utcNow;
            _isConnected = isConnected;
        }

        /// <summary>
        /// Starts the automatic flush timer.
        /// </summary>
        public void Start(MonoBehaviour coroutineRunner)
        {
            _coroutineRunner = coroutineRunner;
            _isRunning = true;
            StartFlushTimer();
            PostHogLogger.Debug("ReplayQueue started");
        }

        /// <summary>
        /// Stops the automatic flush timer.
        /// </summary>
        public void Stop()
        {
            _isRunning = false;
            StopFlushTimer();
            PostHogLogger.Debug("ReplayQueue stopped");
        }

        /// <summary>
        /// Enqueues a snapshot event for sending.
        /// </summary>
        public void Enqueue(List<RREvent> snapshotData)
        {
            if (snapshotData == null || snapshotData.Count == 0)
                return;

            var sessionId = _getSessionId();
            if (string.IsNullOrEmpty(sessionId))
            {
                PostHogLogger.Warning("No session ID available, skipping replay event");
                return;
            }

            var evt = SnapshotEvent.Create(_apiKey, _getDistinctId(), sessionId, snapshotData);

            lock (_lock)
            {
                if (_queue.Count >= _config.MaxQueueSize)
                {
                    _queue.RemoveAt(0);
                    PostHogLogger.Warning(
                        $"Replay queue full ({_config.MaxQueueSize}), dropped oldest event"
                    );
                }

                _queue.Add(evt);
                PostHogLogger.Debug($"Enqueued replay event with {snapshotData.Count} snapshots");
            }

            FlushIfOverThreshold();
        }

        /// <summary>
        /// Gets the current number of events in the queue.
        /// </summary>
        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _queue.Count;
                }
            }
        }

        /// <summary>
        /// Flushes all events in the queue.
        /// </summary>
        /// <param name="prepareInline">Build the first batch's body on the main thread, so its request starts
        /// before the coroutine first yields. It is sent uncompressed, because compressing it would block the
        /// main thread. Use it when the app is about to be suspended.</param>
        public void Flush(bool prepareInline = false)
        {
            if (!_isRunning)
            {
                PostHogLogger.Debug("ReplayQueue not running, skipping flush");
                return;
            }

            if (_coroutineRunner != null)
            {
                _coroutineRunner.StartCoroutine(FlushCoroutine(prepareInline));
            }
        }

        /// <summary>
        /// Clears all events from the queue.
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _queue.Clear();
                PostHogLogger.Debug("Replay queue cleared");
            }
        }

        void FlushIfOverThreshold()
        {
            int count = Count;
            if (count >= _config.FlushAt)
            {
                PostHogLogger.Debug(
                    $"Replay queue at threshold ({count}/{_config.FlushAt}), triggering flush"
                );
                Flush();
            }
        }

        void StartFlushTimer()
        {
            StopFlushTimer();
            if (_coroutineRunner != null && _isRunning)
            {
                _flushTimerCoroutine = _coroutineRunner.StartCoroutine(FlushTimerCoroutine());
            }
        }

        void StopFlushTimer()
        {
            if (_flushTimerCoroutine != null && _coroutineRunner != null)
            {
                _coroutineRunner.StopCoroutine(_flushTimerCoroutine);
                _flushTimerCoroutine = null;
            }
        }

        IEnumerator FlushTimerCoroutine()
        {
            while (_isRunning)
            {
                yield return new WaitForSeconds(_config.FlushIntervalSeconds);

                if (_isRunning && Count > 0)
                {
                    PostHogLogger.Debug("Replay flush timer triggered");
                    yield return FlushCoroutine();
                }
            }
        }

        internal IEnumerator FlushCoroutine(bool prepareInline = false)
        {
            lock (_lock)
            {
                // A flush already in flight makes an inline flush skip too. If it is still preparing on the
                // worker when the app is suspended, its batch waits until the app resumes. That window is
                // the prepare time (~100 ms) of each flush, so it is accepted rather than finished
                // synchronously. A flush waiting on its response skips this one the same way main did.
                if (_isFlushing)
                {
                    PostHogLogger.Debug("Already flushing replay queue, skipping");
                    yield break;
                }
                _isFlushing = true;
            }

            // Known-offline periods do not consume a request or retry state.
            if (!_isConnected())
            {
                PostHogLogger.Debug("No network connectivity, skipping replay flush");
                _isFlushing = false;
                yield break;
            }

            if (_pausedUntil.HasValue && _utcNow() < _pausedUntil.Value)
            {
                PostHogLogger.Debug($"Replay queue paused until {_pausedUntil.Value}");
                _isFlushing = false;
                yield break;
            }

            try
            {
                while (true)
                {
                    List<SnapshotEvent> batch;
                    lock (_lock)
                    {
                        if (_queue.Count == 0)
                            break;

                        int batchSize = Math.Min(_queue.Count, _adjustedMaxBatchSize);
                        batch = new List<SnapshotEvent>(_queue.GetRange(0, batchSize));
                    }

                    if (batch.Count == 0)
                        break;

                    PostHogLogger.Debug($"Flushing batch of {batch.Count} replay events");

                    var success = false;
                    var statusCode = 0;
                    yield return _sendBatch(batch, prepareInline, (result, code) =>
                    {
                        success = result;
                        statusCode = code;
                    });

                    if (success)
                    {
                        RemoveBatch(batch);
                        ResetRetryState();
                        PostHogLogger.Debug($"Successfully sent {batch.Count} replay events");
                        // Only the first batch has to start before a suspend, and later batches would block
                        // the main thread again.
                        prepareInline = false;
                        continue;
                    }

                    if (statusCode == 413 && prepareInline)
                    {
                        // It was sent uncompressed. The next flush compresses it, and may be accepted.
                        PauseForRetry();
                    }
                    else if (statusCode == 413)
                    {
                        if (batch.Count == 1)
                        {
                            RemoveBatch(batch);
                            ResetRetryState();
                            PostHogLogger.Warning(
                                "Dropped oversized replay event after a singleton batch received HTTP 413"
                            );
                        }
                        else
                        {
                            _adjustedMaxBatchSize = RetryQueuePolicy.ReducedBatchSize(batch.Count);
                            PostHogLogger.Warning(
                                $"Replay payload too large, reducing batch size to {_adjustedMaxBatchSize}"
                            );
                            PauseForRetry();
                        }
                    }
                    else if (RetryQueuePolicy.ShouldDelete(statusCode))
                    {
                        RemoveBatch(batch);
                        ResetRetryState();
                    }
                    else
                    {
                        PauseForRetry();
                    }
                    break;
                }
            }
            finally
            {
                _isFlushing = false;
            }
        }

        void RemoveBatch(List<SnapshotEvent> batch)
        {
            lock (_lock)
            {
                foreach (var sentEvent in batch)
                {
                    _queue.Remove(sentEvent);
                }
            }
        }

        void PauseForRetry()
        {
            if (_retryCount < int.MaxValue)
            {
                _retryCount++;
            }
            var delay = RetryQueuePolicy.GetRetryDelay(_retryCount);
            _pausedUntil = RetryQueuePolicy.AddDelay(_utcNow(), delay);
            PostHogLogger.Warning($"Replay flush failed, retrying in {delay.TotalSeconds:0.###}s");
        }

        void ResetRetryState()
        {
            _retryCount = 0;
            _pausedUntil = null;
        }

        IEnumerator SendBatch(
            List<SnapshotEvent> events,
            bool prepareInline,
            Action<bool, int> onComplete
        )
        {
            var url = $"{_host}/s/";

            var serialized = new List<Task<byte[]>>(events.Count);
            foreach (var evt in events)
            {
                serialized.Add(evt.Json);
            }

            Task<(byte[] PayloadBytes, bool UseCompression, Exception CompressionError)> prepare;
            if (prepareInline)
            {
                // The app is about to be suspended, and Unity's loop stops with it. Preparing here lets the
                // request start before the first yield, so the OS sends it before suspending the app.
                prepare = PrepareBodyInline(serialized);
            }
            else
            {
                // Compressing a batch of screenshots takes long on mobile, so it runs on a worker thread while
                // this coroutine waits. None of it touches Unity APIs.
                prepare = Task.Run(() => PrepareBody(serialized));
                while (!prepare.IsCompleted)
                {
                    yield return null;
                }
            }

            if (prepare.IsFaulted || prepare.IsCanceled)
            {
                PostHogLogger.Error(
                    "Failed to serialize replay batch",
                    prepare.Exception?.GetBaseException()
                );
                // The same batch would fail again, so drop it like a rejected request instead of retrying it.
                onComplete?.Invoke(false, 400);
                yield break;
            }

            var (payloadBytes, useCompression, compressionError) = prepare.Result;
            if (compressionError != null)
            {
                PostHogLogger.Warning(
                    $"Failed to gzip replay batch, sending uncompressed: {compressionError.Message}"
                );
            }
            PostHogLogger.Debug(
                $"Sending replay batch to {url} (size: {payloadBytes.Length} bytes)"
            );

            using var request = new UnityWebRequest(url, "POST");
            request.uploadHandler = new UploadHandlerRaw(payloadBytes);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Accept", "application/json");

            if (useCompression)
            {
                request.SetRequestHeader("Content-Encoding", "gzip");
            }

            request.timeout = TimeoutSeconds;

            yield return request.SendWebRequest();

            int statusCode = (int)request.responseCode;

            if (request.result == UnityWebRequest.Result.Success)
            {
                PostHogLogger.Debug($"Replay batch sent successfully (status: {statusCode})");
                onComplete?.Invoke(true, statusCode);
            }
            else
            {
                PostHogLogger.Warning(
                    $"Replay batch send failed: {request.error} (status: {statusCode})"
                );
                onComplete?.Invoke(false, statusCode);
            }
        }

        /// <summary>
        /// Builds the uncompressed body on the calling thread, returning a failure as a faulted task so the
        /// caller handles both paths the same way. It only waits for a snapshot still being serialized, which
        /// is the last one at most.
        /// </summary>
        internal static Task<(
            byte[] PayloadBytes,
            bool UseCompression,
            Exception CompressionError
        )> PrepareBodyInline(List<Task<byte[]>> serialized)
        {
            try
            {
                return Task.FromResult((JoinAsJsonArray(serialized), false, (Exception)null));
            }
            catch (Exception ex)
            {
                return Task.FromException<(byte[], bool, Exception)>(ex);
            }
        }

        /// <summary>
        /// Runs on a worker thread, so it doesn't log; the caller reports a compression error.
        /// </summary>
        internal static (
            byte[] PayloadBytes,
            bool UseCompression,
            Exception CompressionError
        ) PrepareBody(List<Task<byte[]>> serialized)
        {
            return PreparePayload(JoinAsJsonArray(serialized), CompressGzip);
        }

        static byte[] JoinAsJsonArray(List<Task<byte[]>> serialized)
        {
            var length = serialized.Count + 1; // the brackets, and a comma between items
            foreach (var item in serialized)
            {
                length += item.GetAwaiter().GetResult().Length;
            }

            var body = new byte[length];
            var position = 0;
            foreach (var item in serialized)
            {
                body[position] = (byte)(position == 0 ? '[' : ',');
                position++;
                var json = item.Result;
                Buffer.BlockCopy(json, 0, body, position, json.Length);
                position += json.Length;
            }
            body[position] = (byte)']';
            return body;
        }

        internal static (
            byte[] PayloadBytes,
            bool UseCompression,
            Exception CompressionError
        ) PreparePayload(byte[] bodyBytes, Func<byte[], byte[]> compressGzip)
        {
            try
            {
                return (compressGzip(bodyBytes), true, null);
            }
            catch (Exception ex)
            {
                return (bodyBytes, false, ex);
            }
        }

        static byte[] CompressGzip(byte[] data)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress))
            {
                gzip.Write(data, 0, data.Length);
            }
            return output.ToArray();
        }
    }

    /// <summary>
    /// A $snapshot event for session replay, serialized on a worker thread as soon as it is created, so nothing
    /// is left to do for it on the main thread when it is sent.
    /// </summary>
    class SnapshotEvent
    {
        public string Uuid { get; set; }

        /// <summary>
        /// The event as UTF-8 JSON.
        /// </summary>
        public Task<byte[]> Json { get; set; }

        public static SnapshotEvent Create(
            string apiKey,
            string distinctId,
            string sessionId,
            List<RREvent> snapshotData
        )
        {
            var uuid = UuidV7.Generate();
            var timestamp = UtcTimestamp.Now();
            return new SnapshotEvent
            {
                Uuid = uuid,
                Json = Task.Run(() =>
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            ToDictionary(
                                uuid,
                                timestamp,
                                apiKey,
                                distinctId,
                                sessionId,
                                snapshotData
                            )
                        )
                    )
                ),
            };
        }

        static Dictionary<string, object> ToDictionary(
            string uuid,
            string timestamp,
            string apiKey,
            string distinctId,
            string sessionId,
            List<RREvent> snapshotData
        )
        {
            var snapshotDataDicts = new List<Dictionary<string, object>>();
            foreach (var evt in snapshotData)
            {
                snapshotDataDicts.Add(evt.ToDictionary());
            }

            return new Dictionary<string, object>
            {
                ["uuid"] = uuid,
                ["event"] = "$snapshot",
                ["distinct_id"] = distinctId,
                ["timestamp"] = timestamp,
                ["api_key"] = apiKey,
                ["properties"] = new Dictionary<string, object>
                {
                    ["$snapshot_source"] = "mobile",
                    ["$session_id"] = sessionId,
                    ["$window_id"] = sessionId, // Required for session replay
                    ["$snapshot_data"] = snapshotDataDicts,
                    ["$lib"] = SdkInfo.LibraryName,
                    ["$lib_version"] = SdkInfo.Version,
                },
            };
        }
    }
}
