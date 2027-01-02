using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace PostHogUnity
{
    /// <summary>
    /// Manages the event queue with batching, persistence, and automatic flushing.
    /// </summary>
    class EventQueue
    {
        readonly PostHogConfig _config;
        readonly IStorageProvider _storage;
        readonly Func<string, Action<bool, int>, IEnumerator> _sendBatch;
        readonly Func<DateTime> _utcNow;
        readonly Func<bool> _isConnected;
        readonly object _lock = new();

        bool _isRunning;
        bool _isFlushing;

        // The batch a flush is preparing on the worker, null once its request starts. An inline flush takes it
        // over, and the flush that lost it ends when it sees that _flushId isn't its own.
        Task<PreparedBatch> _preparing;
        int _flushId;
        Coroutine _flushTimerCoroutine;
        MonoBehaviour _coroutineRunner;
        DateTime? _pausedUntil;
        int _retryCount;

        // Local adjusted values for batch size (reduced on 413 errors)
        // These are separate from config to avoid mutating shared state
        int _adjustedMaxBatchSize;
        int _adjustedFlushAt;

        public EventQueue(
            PostHogConfig config,
            IStorageProvider storage,
            NetworkClient networkClient
        )
            : this(
                config,
                storage,
                networkClient.SendBatch,
                () => DateTime.UtcNow,
                () => Application.internetReachability != NetworkReachability.NotReachable
            ) { }

        internal EventQueue(
            PostHogConfig config,
            IStorageProvider storage,
            Func<string, Action<bool, int>, IEnumerator> sendBatch,
            Func<DateTime> utcNow,
            Func<bool> isConnected
        )
        {
            _config = config;
            _storage = storage;
            _sendBatch = sendBatch;
            _utcNow = utcNow;
            _isConnected = isConnected;

            // Initialize adjusted values from config
            _adjustedMaxBatchSize = config.MaxBatchSize;
            _adjustedFlushAt = config.FlushAt;

            lock (_lock)
            {
                var dropped = TrimQueueToSize(QueueCapacity);
                LogCapacityDrops(dropped);
            }
        }

        int QueueCapacity => Math.Max(1, _config.MaxQueueSize);

        /// <summary>
        /// Starts the automatic flush timer.
        /// </summary>
        public void Start(MonoBehaviour coroutineRunner)
        {
            _coroutineRunner = coroutineRunner;
            _isRunning = true;
            StartFlushTimer();
            PostHogLogger.Debug("EventQueue started");
        }

        /// <summary>
        /// Stops the automatic flush timer.
        /// </summary>
        public void Stop()
        {
            _isRunning = false;
            StopFlushTimer();
            PostHogLogger.Debug("EventQueue stopped");
        }

        /// <summary>
        /// Enqueues an event for sending.
        /// </summary>
        public void Enqueue(PostHogEvent evt)
        {
            string json;
            try
            {
                json = JsonSerializer.SerializeEvent(evt);
            }
            catch (Exception ex)
            {
                PostHogLogger.Error("Failed to serialize event", ex);
                return;
            }

            lock (_lock)
            {
                var dropped = TrimQueueToSize(QueueCapacity - 1);
                LogCapacityDrops(dropped);

                // Queue identity is deliberately independent from the mutable payload UUID.
                var entryId = GenerateUniqueEntryId();
                _storage.SaveEvent(entryId, json);
                PostHogLogger.Debug($"Enqueued event: {evt.Event}");
            }

            // Check if we should flush
            FlushIfOverThreshold();
        }

        /// <summary>
        /// Flushes all events in the queue.
        /// </summary>
        /// <param name="prepareInline">Wait for the first batch to be prepared, so its request starts before the
        /// coroutine first yields. Use it when the app is about to be suspended or the SDK shut down.</param>
        public void Flush(bool prepareInline = false)
        {
            if (!_isRunning)
            {
                PostHogLogger.Debug("EventQueue not running, skipping flush");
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
                _storage.Clear();
                PostHogLogger.Debug("Queue cleared");
            }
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
                    return _storage.GetEventCount();
                }
            }
        }

        int TrimQueueToSize(int targetSize)
        {
            var dropped = 0;
            while (_storage.GetEventCount() > targetSize)
            {
                var eventIds = _storage.GetEventIds();
                if (eventIds.Count == 0)
                {
                    break;
                }

                _storage.DeleteEvent(eventIds[0]);
                dropped++;
            }
            return dropped;
        }

        void LogCapacityDrops(int dropped)
        {
            if (dropped > 0)
            {
                PostHogLogger.Warning(
                    $"Queue full ({QueueCapacity}), dropped {dropped} oldest event(s)"
                );
            }
        }

        string GenerateUniqueEntryId()
        {
            while (true)
            {
                var entryId = UuidV7.Generate();
                var eventIds = _storage.GetEventIds();
                var exists = false;
                for (int i = 0; i < eventIds.Count; i++)
                {
                    if (eventIds[i] == entryId)
                    {
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                {
                    return entryId;
                }
            }
        }

        void FlushIfOverThreshold()
        {
            int count = Count;
            if (count >= _adjustedFlushAt)
            {
                PostHogLogger.Debug(
                    $"Queue at threshold ({count}/{_adjustedFlushAt}), triggering flush"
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
                    PostHogLogger.Debug("Flush timer triggered");
                    yield return FlushCoroutine();
                }
            }
        }

        public IEnumerator FlushCoroutine(bool prepareInline = false)
        {
            Task<PreparedBatch> takenOver = null;
            int flushId;

            // Prevent concurrent flushes
            lock (_lock)
            {
                if (_isFlushing)
                {
                    if (!prepareInline || _preparing == null)
                    {
                        PostHogLogger.Debug("Already flushing, skipping");
                        yield break;
                    }
                    takenOver = _preparing;
                }
                _isFlushing = true;
                flushId = ++_flushId;
            }

            // Known-offline periods do not consume a request or retry state.
            if (!_isConnected())
            {
                PostHogLogger.Debug("No network connectivity, skipping flush");
                EndFlush();
                yield break;
            }

            // Check if paused due to errors
            if (_pausedUntil.HasValue && _utcNow() < _pausedUntil.Value)
            {
                PostHogLogger.Debug($"Queue paused until {_pausedUntil.Value}");
                EndFlush();
                yield break;
            }

            try
            {
                // Process all batches
                while (true)
                {
                    if (takenOver == null && _storage.GetEventCount() == 0)
                    {
                        break;
                    }

                    _preparing = takenOver ?? PrepareBatch(NextBatchIds());
                    takenOver = null;
                    while (!prepareInline && !_preparing.IsCompleted)
                    {
                        yield return null;
                        if (flushId != _flushId)
                        {
                            yield break;
                        }
                    }
                    var batch = _preparing.GetAwaiter().GetResult();
                    _preparing = null;

                    DeleteInvalidEvents(batch.Invalid);
                    var entries = batch.Entries;
                    if (entries.Count == 0)
                    {
                        // Missing or corrupt entries were removed; continue with the next records.
                        continue;
                    }

                    PostHogLogger.Debug($"Flushing batch of {entries.Count} events");

                    var success = false;
                    var statusCode = 0;

                    yield return _sendBatch(batch.EventsJson, (result, code) =>
                    {
                        success = result;
                        statusCode = code;
                    });

                    if (success)
                    {
                        DeleteEntries(entries);
                        ResetRetryState();
                        PostHogLogger.Debug($"Successfully sent {entries.Count} events");
                        // Only the first batch has to start before a suspend.
                        prepareInline = false;
                        continue;
                    }

                    if (statusCode == 413)
                    {
                        if (entries.Count == 1)
                        {
                            DeleteEntries(entries);
                            ResetRetryState();
                            PostHogLogger.Warning(
                                "Dropped oversized event after a singleton batch received HTTP 413"
                            );
                        }
                        else
                        {
                            _adjustedMaxBatchSize = RetryQueuePolicy.ReducedBatchSize(
                                entries.Count
                            );
                            _adjustedFlushAt = Math.Min(_adjustedFlushAt, _adjustedMaxBatchSize);
                            PostHogLogger.Warning(
                                $"Payload too large, reducing batch size to {_adjustedMaxBatchSize}"
                            );
                            PauseForRetry("Flush failed");
                        }
                    }
                    else if (RetryQueuePolicy.ShouldDelete(statusCode))
                    {
                        DeleteEntries(entries);
                        ResetRetryState();
                    }
                    else
                    {
                        PauseForRetry("Flush failed");
                    }
                    break;
                }
            }
            finally
            {
                if (flushId == _flushId)
                {
                    EndFlush();
                }
            }
        }

        void EndFlush()
        {
            _preparing = null;
            _isFlushing = false;
        }

        List<string> NextBatchIds()
        {
            var eventIds = _storage.GetEventIds();
            int batchSize = Math.Min(eventIds.Count, _adjustedMaxBatchSize);
            // Create batch list without LINQ allocation
            var batchIds = new List<string>(batchSize);
            for (int i = 0; i < batchSize; i++)
            {
                batchIds.Add(eventIds[i]);
            }
            return batchIds;
        }

        void PauseForRetry(string message)
        {
            if (_retryCount < int.MaxValue)
            {
                _retryCount++;
            }
            var delay = RetryQueuePolicy.GetRetryDelay(_retryCount);
            _pausedUntil = RetryQueuePolicy.AddDelay(_utcNow(), delay);
            PostHogLogger.Warning($"{message}, retrying in {delay.TotalSeconds:0.###}s");
        }

        void ResetRetryState()
        {
            _retryCount = 0;
            _pausedUntil = null;
        }

        void DeleteEntries(List<QueuedEvent> entries)
        {
            foreach (var entry in entries)
            {
                _storage.DeleteEvent(entry.StorageId);
            }
        }

        /// <summary>
        /// Loads, checks and serializes the events. On the worker for file storage; other storage (PlayerPrefs)
        /// only works on the main thread, and WebGL has no other thread, so there it is done on return.
        /// </summary>
        Task<PreparedBatch> PrepareBatch(List<string> eventIds)
        {
            if (_storage is FileStorageProvider fileStorage)
            {
                // Requested before this returns, so a Clear right after Flush doesn't drop them.
                var loading = fileStorage.LoadEventsAsync(eventIds);
                return Task.Run(async () => PrepareBatch(eventIds, await loading));
            }

            var jsons = new List<string>(eventIds.Count);
            foreach (var id in eventIds)
            {
                jsons.Add(LoadEvent(id));
            }
            return Task.FromResult(PrepareBatch(eventIds, jsons));
        }

        string LoadEvent(string id)
        {
            try
            {
                return _storage.LoadEvent(id);
            }
            catch (Exception ex)
            {
                PostHogLogger.Error($"Failed to load event {id}", ex);
                return null;
            }
        }

        static PreparedBatch PrepareBatch(List<string> eventIds, List<string> jsons)
        {
            var batch = new PreparedBatch();
            var events = new List<PostHogEvent>(jsons.Count);
            for (int i = 0; i < jsons.Count; i++)
            {
                var loaded = DeserializeEvent(eventIds[i], jsons[i]);
                if (loaded.Event == null)
                {
                    batch.Invalid.Add(loaded);
                    continue;
                }
                batch.Entries.Add(new QueuedEvent(loaded.StorageId, loaded.Event));
                events.Add(loaded.Event);
            }
            batch.EventsJson = JsonSerializer.SerializeEvents(events);
            return batch;
        }

        void DeleteInvalidEvents(List<LoadedEvent> invalid)
        {
            foreach (var item in invalid)
            {
                if (item.Error != null)
                {
                    PostHogLogger.Error("Failed to deserialize event", item.Error);
                }
                _storage.DeleteEvent(item.StorageId);
            }
        }

        /// <summary>
        /// May run on a worker thread, so it doesn't log; the caller reports the error.
        /// </summary>
        static LoadedEvent DeserializeEvent(string storageId, string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                return new LoadedEvent(storageId, null, null);
            }

            try
            {
                var dict = JsonSerializer.DeserializeDictionary(json);
                if (dict == null)
                {
                    return new LoadedEvent(storageId, null, null);
                }

                var evt = new PostHogEvent
                {
                    Uuid = dict.TryGetValue("uuid", out var uuid) ? uuid?.ToString() : null,
                    Event = dict.TryGetValue("event", out var eventName)
                        ? eventName?.ToString()
                        : null,
                    DistinctId = dict.TryGetValue("distinct_id", out var distinctId)
                        ? distinctId?.ToString()
                        : null,
                    Timestamp = dict.TryGetValue("timestamp", out var timestamp)
                        ? timestamp?.ToString()
                        : null,
                    Properties =
                        dict.TryGetValue("properties", out var props)
                        && props is Dictionary<string, object> propsDict
                            ? propsDict
                            : new Dictionary<string, object>(),
                };
                return new LoadedEvent(storageId, evt, null);
            }
            catch (Exception ex)
            {
                return new LoadedEvent(storageId, null, ex);
            }
        }

        sealed class PreparedBatch
        {
            public List<QueuedEvent> Entries { get; } = new();

            // Missing or corrupt, to delete from storage.
            public List<LoadedEvent> Invalid { get; } = new();
            public string EventsJson { get; set; }
        }

        readonly struct LoadedEvent
        {
            public LoadedEvent(string storageId, PostHogEvent evt, Exception error)
            {
                StorageId = storageId;
                Event = evt;
                Error = error;
            }

            public string StorageId { get; }

            // Null when the event is missing or corrupt.
            public PostHogEvent Event { get; }
            public Exception Error { get; }
        }

        sealed class QueuedEvent
        {
            public QueuedEvent(string storageId, PostHogEvent evt)
            {
                StorageId = storageId;
                Event = evt;
            }

            public string StorageId { get; }
            public PostHogEvent Event { get; }
        }
    }

    static class RetryQueuePolicy
    {
        const int RetryDelaySeconds = 5;
        const int MaxRetryDelaySeconds = 30;

        public static bool ShouldDelete(int statusCode)
        {
            if (
                statusCode == 0
                || statusCode == 408
                || statusCode == 413
                || statusCode == 429
                || (statusCode >= 300 && statusCode < 400)
                || statusCode >= 500
            )
            {
                return false;
            }

            return statusCode >= 400 && statusCode < 500;
        }

        public static int ReducedBatchSize(int failedBatchSize)
        {
            return Math.Max(1, failedBatchSize / 2);
        }

        public static TimeSpan GetRetryDelay(int retryCount)
        {
            var seconds = Math.Min((long)retryCount * RetryDelaySeconds, MaxRetryDelaySeconds);
            return TimeSpan.FromSeconds(seconds);
        }

        public static DateTime AddDelay(DateTime now, TimeSpan delay)
        {
            var remaining = DateTime.MaxValue - now;
            return delay >= remaining ? DateTime.MaxValue : now.Add(delay);
        }
    }
}
