using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace PostHogUnity
{
    /// <summary>
    /// File-based storage provider for Standalone and Mobile platforms.
    /// Uses one file per event for crash resilience.
    /// Event files are written and deleted on a worker thread, one at a time and in the order they were
    /// requested, so a call returns before the file changes. <see cref="FlushPendingWrites"/> waits for all of
    /// them. State is written before the call returns, so a crash right after it can't bring back the last one.
    /// </summary>
    public class FileStorageProvider : IStorageProvider
    {
        string _queuePath;
        string _statePath;
        readonly object _lock = new();
        List<string> _eventIds;

        // The last file operation requested. Each one starts when the one before it ends, so a load, a delete
        // or a clear always sees the files as they were left by what was requested before it.
        readonly object _workLock = new();
        Task _lastWork = Task.CompletedTask;

        // Failures on the worker, logged by the next call, because Unity's logging stays on the caller's thread.
        readonly ConcurrentQueue<Action> _failureLogs = new();

        /// <inheritdoc />
        public void Initialize(string basePath)
        {
            _queuePath = Path.Combine(basePath, "queue");
            _statePath = Path.Combine(basePath, "state");

            try
            {
                Directory.CreateDirectory(_queuePath);
                Directory.CreateDirectory(_statePath);
            }
            catch (Exception ex)
            {
                PostHogLogger.Error("Failed to create storage directories", ex);
            }

            LoadEventIds();
        }

        void LoadEventIds()
        {
            lock (_lock)
            {
                _eventIds = new List<string>();

                try
                {
                    if (Directory.Exists(_queuePath))
                    {
                        // Avoid LINQ allocation - sort array in place
                        var files = Directory.GetFiles(_queuePath, "*.json");
                        Array.Sort(files); // UUID v7 filenames are time-sortable

                        // Extract filenames without extension
                        for (int i = 0; i < files.Length; i++)
                        {
                            _eventIds.Add(Path.GetFileNameWithoutExtension(files[i]));
                        }

                        PostHogLogger.Debug($"Loaded {_eventIds.Count} events from disk");
                    }
                }
                catch (Exception ex)
                {
                    PostHogLogger.Error("Failed to load event index", ex);
                }
            }
        }

        /// <inheritdoc />
        public void SaveEvent(string id, string jsonData)
        {
            // Add to index immediately so the event is counted
            lock (_lock)
            {
                if (!_eventIds.Contains(id))
                {
                    _eventIds.Add(id);
                }
            }

            var filePath = GetEventFilePath(id);
            RunInOrder(() =>
            {
                try
                {
                    File.WriteAllText(filePath, jsonData);
                }
                catch (Exception ex)
                {
                    _failureLogs.Enqueue(() =>
                        PostHogLogger.Error($"Failed to save event {id}", ex)
                    );
                    // Remove from index if write failed
                    lock (_lock)
                    {
                        _eventIds.Remove(id);
                    }
                }
            });
        }

        /// <inheritdoc />
        public string LoadEvent(string id)
        {
            WaitForPendingWork();
            return ReadEvent(id);
        }

        /// <summary>
        /// Loads events on the worker thread, after the file operations requested before this call and before
        /// the ones requested after it.
        /// </summary>
        /// <returns>The serialized events in the order of <paramref name="ids"/>, null for one not found.</returns>
        internal Task<List<string>> LoadEventsAsync(List<string> ids)
        {
            var events = new List<string>(ids.Count);
            return RunInOrder(() =>
                {
                    foreach (var id in ids)
                    {
                        events.Add(ReadEvent(id));
                    }
                })
                .ContinueWith(
                    _ => events,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
        }

        string ReadEvent(string id)
        {
            try
            {
                var filePath = GetEventFilePath(id);
                return File.Exists(filePath) ? File.ReadAllText(filePath) : null;
            }
            catch (Exception ex)
            {
                _failureLogs.Enqueue(() => PostHogLogger.Error($"Failed to load event {id}", ex));
                return null;
            }
        }

        /// <inheritdoc />
        public void DeleteEvent(string id)
        {
            lock (_lock)
            {
                _eventIds.Remove(id);
            }

            RunInOrder(() => TryDeleteFile(GetEventFilePath(id)));
            PostHogLogger.Debug($"Deleted event {id}");
        }

        /// <inheritdoc />
        public IReadOnlyList<string> GetEventIds()
        {
            lock (_lock)
            {
                return _eventIds.AsReadOnly();
            }
        }

        /// <inheritdoc />
        public int GetEventCount()
        {
            lock (_lock)
            {
                return _eventIds.Count;
            }
        }

        /// <inheritdoc />
        public void Clear()
        {
            string[] ids;
            lock (_lock)
            {
                ids = _eventIds.ToArray();
                _eventIds.Clear();
            }

            RunInOrder(() =>
            {
                foreach (var id in ids)
                {
                    TryDeleteFile(GetEventFilePath(id));
                }
            });
            PostHogLogger.Debug("Cleared all events");
        }

        /// <summary>
        /// Waits for all requested file operations to complete.
        /// Call this before app shutdown to ensure all events are persisted.
        /// </summary>
        public void FlushPendingWrites()
        {
            WaitForPendingWork();
            LogFailures();
        }

        internal Task RunInOrder(Action work)
        {
            LogFailures();
            lock (_workLock)
            {
                // The work handles its own exceptions: a failed one must not stop those after it.
                _lastWork = _lastWork.ContinueWith(
                    _ => work(),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default
                );
                return _lastWork;
            }
        }

        void WaitForPendingWork()
        {
            Task lastWork;
            lock (_workLock)
            {
                lastWork = _lastWork;
            }
            lastWork.Wait();
        }

        void LogFailures()
        {
            while (_failureLogs.TryDequeue(out var log))
            {
                log();
            }
        }

        /// <inheritdoc />
        public void SaveState(string key, string jsonData)
        {
            try
            {
                var filePath = GetStateFilePath(key);
                File.WriteAllText(filePath, jsonData);
                PostHogLogger.Debug($"Saved state {key}");
            }
            catch (Exception ex)
            {
                PostHogLogger.Error($"Failed to save state {key}", ex);
            }
        }

        /// <inheritdoc />
        public string LoadState(string key)
        {
            try
            {
                var filePath = GetStateFilePath(key);
                if (File.Exists(filePath))
                {
                    return File.ReadAllText(filePath);
                }
            }
            catch (Exception ex)
            {
                PostHogLogger.Error($"Failed to load state {key}", ex);
            }

            return null;
        }

        /// <inheritdoc />
        public void DeleteState(string key)
        {
            try
            {
                var filePath = GetStateFilePath(key);
                TryDeleteFile(filePath);
                PostHogLogger.Debug($"Deleted state {key}");
            }
            catch (Exception ex)
            {
                PostHogLogger.Error($"Failed to delete state {key}", ex);
            }
        }

        string GetEventFilePath(string id)
        {
            return Path.Combine(_queuePath, $"{id}.json");
        }

        string GetStateFilePath(string key)
        {
            return Path.Combine(_statePath, $"{key}.json");
        }

        void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                _failureLogs.Enqueue(() =>
                    PostHogLogger.Warning($"Failed to delete file {path}: {ex.Message}")
                );
            }
        }
    }
}
