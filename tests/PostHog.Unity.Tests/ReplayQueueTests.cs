using System.Collections;
using System.Reflection;
using PostHogUnity.SessionReplay;

namespace PostHogUnity.Tests
{
    [Collection("UnityGlobals")]
    public class ReplayQueueTests
    {
        [Fact]
        public void EnqueueCreatesReplayEnvelopeWithUtcTimestamp()
        {
            var queue = new ReplayQueue(
                new PostHogSessionReplayConfig(),
                "test-api-key",
                "https://example.com",
                () => "distinct-id",
                () => "session-id"
            );

            queue.Enqueue(new List<RREvent> { RREvent.CreateMeta(100, 200, "Home", 123L) });

            var envelope = Assert.Single(GetQueuedEvents(queue));
            using var json = System.Text.Json.JsonDocument.Parse(envelope.Json.Result);
            var serialized = json.RootElement;
            Assert.Matches(
                @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z$",
                serialized.GetProperty("timestamp").GetString()
            );
            Assert.True(Guid.TryParse(envelope.Uuid, out _));
            Assert.Equal("$snapshot", serialized.GetProperty("event").GetString());
            Assert.Equal("test-api-key", serialized.GetProperty("api_key").GetString());
            Assert.Equal("distinct-id", serialized.GetProperty("distinct_id").GetString());
            Assert.Equal(envelope.Uuid, serialized.GetProperty("uuid").GetString());
            var properties = serialized.GetProperty("properties");
            Assert.Equal("session-id", properties.GetProperty("$session_id").GetString());
            Assert.Equal("session-id", properties.GetProperty("$window_id").GetString());
            Assert.Equal("mobile", properties.GetProperty("$snapshot_source").GetString());
            var snapshot = Assert.Single(properties.GetProperty("$snapshot_data").EnumerateArray());
            Assert.Equal(123L, snapshot.GetProperty("timestamp").GetInt64());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Enqueue_WithoutSession_DropsSnapshot(string sessionId)
        {
            var queue = new ReplayQueue(
                new PostHogSessionReplayConfig(),
                "key",
                "https://example.com",
                () => "user",
                () => sessionId
            );
            queue.Enqueue(new List<RREvent> { RREvent.CreateMeta(100, 200, "Home", 123L) });
            Assert.Equal(0, queue.Count);
        }

        [Fact]
        public void Enqueue_EmptySnapshots_DoesNotCreateEnvelope()
        {
            var queue = new ReplayQueue(
                new PostHogSessionReplayConfig(),
                "key",
                "https://example.com",
                () => "user",
                () => "session"
            );
            queue.Enqueue(null);
            queue.Enqueue(new List<RREvent>());
            Assert.Equal(0, queue.Count);
        }

        [Fact]
        public void Clear_RemovesQueuedSnapshots()
        {
            var queue = new ReplayQueue(
                new PostHogSessionReplayConfig(),
                "key",
                "https://example.com",
                () => "user",
                () => "session"
            );
            queue.Enqueue(new List<RREvent> { RREvent.CreateMeta(100, 200, "Home", 123L) });
            Assert.Equal(1, queue.Count);
            queue.Clear();
            Assert.Equal(0, queue.Count);
        }

        [Theory]
        [InlineData("[{\"n\":1}]", "{\"n\":1}")]
        [InlineData(
            "[{\"text\":\"caf\u00e9\"},{\"n\":2},{}]",
            "{\"text\":\"caf\u00e9\"}",
            "{\"n\":2}",
            "{}"
        )]
        public async Task PreparedBodyIsAJsonArrayOfTheSnapshots(
            string expected,
            params string[] snapshots
        )
        {
            var serialized = Serialized(snapshots);

            var compressed = ReplayQueue.PrepareBody(serialized);
            var inline = await ReplayQueue.PrepareBodyInline(serialized);

            Assert.Null(compressed.CompressionError);
            Assert.True(compressed.UseCompression);
            using var input = new MemoryStream(compressed.PayloadBytes);
            using var gzip = new System.IO.Compression.GZipStream(
                input,
                System.IO.Compression.CompressionMode.Decompress
            );
            using var reader = new StreamReader(gzip, System.Text.Encoding.UTF8);
            Assert.Equal(expected, reader.ReadToEnd());
            // Compressing would block the main thread.
            Assert.False(inline.UseCompression);
            Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(inline.PayloadBytes));
        }

        [Fact]
        public void PrepareBodyInlineReturnsSerializationFailureAsFaultedTask()
        {
            var serialized = Serialized("{}");
            serialized.Add(Task.FromException<byte[]>(new InvalidOperationException("bad value")));

            var prepare = ReplayQueue.PrepareBodyInline(serialized);

            Assert.True(prepare.IsFaulted);
            Assert.IsType<InvalidOperationException>(prepare.Exception.GetBaseException());
        }

        [Fact]
        public void InlineBatchTooLargeIsKeptForACompressedRetry()
        {
            var harness = new ReplayHarness();
            harness.Enqueue("retained");
            harness.Results.Enqueue((false, 413));

            RunCoroutine(harness.Queue.FlushCoroutine(prepareInline: true));
            Assert.Equal(1, harness.Queue.Count);

            harness.Now = harness.Now.AddSeconds(5);
            harness.Results.Enqueue((true, 200));
            RunCoroutine(harness.Queue.FlushCoroutine());
            Assert.Equal(new[] { true, false }, harness.PrepareInline);
            Assert.Equal(0, harness.Queue.Count);
        }

        static List<Task<byte[]>> Serialized(params string[] snapshots)
        {
            return snapshots
                .Select(json => Task.FromResult(System.Text.Encoding.UTF8.GetBytes(json)))
                .ToList();
        }

        [Fact]
        public void InlineFlushPreparesOnlyTheFirstBatchInline()
        {
            var harness = new ReplayHarness();
            // MaxBatchSize is 10, so this is two batches.
            for (var i = 0; i < 12; i++)
                harness.Enqueue($"event-{i}");
            harness.Results.Enqueue((true, 200));
            harness.Results.Enqueue((true, 200));

            RunCoroutine(harness.Queue.FlushCoroutine(prepareInline: true));

            Assert.Equal(new[] { 10, 2 }, harness.Attempts.Select(batch => batch.Count));
            Assert.Equal(new[] { true, false }, harness.PrepareInline);
            Assert.Empty(GetQueuedEvents(harness.Queue));
        }

        [Fact]
        public void DefaultFlushPreparesOnTheWorker()
        {
            var harness = new ReplayHarness();
            harness.Enqueue("event");
            harness.Results.Enqueue((true, 200));

            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Equal(new[] { false }, harness.PrepareInline);
        }

        [Fact]
        public void InlineFlushRetriesWithTheWorkerAfterAFailure()
        {
            var harness = new ReplayHarness();
            harness.Enqueue("retained");
            harness.Results.Enqueue((false, 503));

            RunCoroutine(harness.Queue.FlushCoroutine(prepareInline: true));
            harness.Now = harness.Now.AddSeconds(5);
            harness.Results.Enqueue((true, 200));
            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Equal(new[] { true, false }, harness.PrepareInline);
            Assert.Empty(GetQueuedEvents(harness.Queue));
        }

        [Fact]
        public void PreparePayloadCompressesSmallPayloads()
        {
            var bodyBytes = new byte[16];
            var compressedBytes = new byte[] { 1, 2, 3 };

            var (payloadBytes, useCompression, compressionError) = ReplayQueue.PreparePayload(
                bodyBytes,
                bytes =>
                {
                    Assert.Same(bodyBytes, bytes);
                    return compressedBytes;
                }
            );

            Assert.Same(compressedBytes, payloadBytes);
            Assert.True(useCompression);
            Assert.Null(compressionError);
        }

        [Fact]
        public void PreparePayloadFallsBackToUncompressedWhenCompressionFails()
        {
            var bodyBytes = new byte[16];

            var (payloadBytes, useCompression, compressionError) = ReplayQueue.PreparePayload(
                bodyBytes,
                _ => throw new InvalidOperationException("gzip failed")
            );

            Assert.Same(bodyBytes, payloadBytes);
            Assert.False(useCompression);
            Assert.Equal("gzip failed", compressionError.Message);
        }

        [Theory]
        [InlineData(408)]
        [InlineData(429)]
        [InlineData(500)]
        [InlineData(503)]
        public void RetryableFailuresRetainReplayEvents(int statusCode)
        {
            var harness = new ReplayHarness();
            harness.Enqueue("retained");
            var uuid = Assert.Single(GetQueuedEvents(harness.Queue)).Uuid;
            harness.Results.Enqueue((false, statusCode));

            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Equal(uuid, Assert.Single(GetQueuedEvents(harness.Queue)).Uuid);
            Assert.Single(harness.Attempts);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(503)]
        public void MultipleRetryableFailuresThenSuccessResetRetryState(int statusCode)
        {
            var harness = new ReplayHarness();
            harness.Enqueue("retained");
            var entry = Assert.Single(GetQueuedEvents(harness.Queue));
            var delays = new[] { 5, 10, 15, 20, 25, 30, 30, 30 };

            for (var attempt = 0; attempt < delays.Length; attempt++)
            {
                harness.Results.Enqueue((false, statusCode));
                RunCoroutine(harness.Queue.FlushCoroutine());

                Assert.Equal(attempt + 1, harness.Attempts.Count);
                Assert.Same(entry, Assert.Single(GetQueuedEvents(harness.Queue)));
                harness.Now = harness.Now.AddSeconds(delays[attempt]).AddTicks(-1);
                RunCoroutine(harness.Queue.FlushCoroutine());
                Assert.Equal(attempt + 1, harness.Attempts.Count);
                harness.Now = harness.Now.AddTicks(1);
            }

            harness.Results.Enqueue((true, 200));
            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Equal(delays.Length + 1, harness.Attempts.Count);
            Assert.All(harness.Attempts, batch => Assert.Same(entry, Assert.Single(batch)));
            Assert.Empty(GetQueuedEvents(harness.Queue));

            harness.Enqueue("fresh");
            var freshEntry = Assert.Single(GetQueuedEvents(harness.Queue));
            harness.Results.Enqueue((false, statusCode));
            RunCoroutine(harness.Queue.FlushCoroutine());
            Assert.Equal(delays.Length + 2, harness.Attempts.Count);
            Assert.Equal(freshEntry, Assert.Single(GetQueuedEvents(harness.Queue)));

            harness.Now = harness.Now.AddSeconds(5).AddTicks(-1);
            RunCoroutine(harness.Queue.FlushCoroutine());
            Assert.Equal(delays.Length + 2, harness.Attempts.Count);
            harness.Now = harness.Now.AddTicks(1);
            harness.Results.Enqueue((true, 200));
            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Equal(delays.Length + 3, harness.Attempts.Count);
            Assert.Empty(GetQueuedEvents(harness.Queue));
        }

        [Fact]
        public void SuccessfulInFlightBatchDoesNotAcknowledgeReplayReplacements()
        {
            var harness = new ReplayHarness(maxQueueSize: 3);
            harness.Enqueue("a");
            harness.Enqueue("b");
            harness.Enqueue("c");
            var replaced = false;
            harness.OnSend = _ =>
            {
                if (replaced)
                    return;
                replaced = true;
                harness.Enqueue("x");
                harness.Enqueue("y");
                harness.Enqueue("z");
            };
            harness.Results.Enqueue((true, 200));
            harness.Results.Enqueue((false, 503));

            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Equal(2, harness.Attempts.Count);
            Assert.Equal(3, harness.Queue.Count);
            Assert.Equal(
                harness.Attempts[1].Select(evt => evt.Uuid),
                GetQueuedEvents(harness.Queue).Select(evt => evt.Uuid)
            );
        }

        [Theory]
        [InlineData(true, 200)]
        [InlineData(false, 400)]
        public void InFlightCompletionPreservesIdenticalReplayReplacements(
            bool success,
            int statusCode
        )
        {
            var harness = new ReplayHarness(maxQueueSize: 3);
            for (var i = 0; i < 3; i++)
                harness.Enqueue("identical");
            var originals = GetQueuedEvents(harness.Queue).ToArray();
            var payload = originals[0];
            void MatchPayload(SnapshotEvent evt)
            {
                evt.Uuid = payload.Uuid;
                evt.Json = payload.Json;
            }
            foreach (var evt in originals)
                MatchPayload(evt);
            SnapshotEvent[] replacements = null;
            harness.OnSend = _ =>
            {
                if (replacements != null)
                    return;
                for (var i = 0; i < 3; i++)
                    harness.Enqueue("identical");
                replacements = GetQueuedEvents(harness.Queue).ToArray();
                foreach (var evt in replacements)
                    MatchPayload(evt);
            };
            harness.Results.Enqueue((success, statusCode));
            if (success)
                harness.Results.Enqueue((false, 503));

            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Equal(replacements, GetQueuedEvents(harness.Queue));
            Assert.All(replacements, evt => Assert.DoesNotContain(evt, originals));
            harness.Now = harness.Now.AddSeconds(5);
            harness.Results.Enqueue((true, 200));
            RunCoroutine(harness.Queue.FlushCoroutine());
            Assert.Equal(replacements, harness.Attempts.Last());
            Assert.Empty(GetQueuedEvents(harness.Queue));
        }

        [Fact]
        public void PayloadTooLargeShrinksReplayBatchThenDropsOnlySingleton()
        {
            var harness = new ReplayHarness();
            for (var i = 0; i < 4; i++)
            {
                harness.Enqueue($"event-{i}");
            }
            harness.Results.Enqueue((false, 413));
            harness.Results.Enqueue((false, 413));
            harness.Results.Enqueue((false, 413));

            RunCoroutine(harness.Queue.FlushCoroutine());
            harness.Now = harness.Now.AddSeconds(5);
            RunCoroutine(harness.Queue.FlushCoroutine());
            harness.Now = harness.Now.AddSeconds(10);
            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Equal(new[] { 4, 2, 1 }, harness.Attempts.Select(batch => batch.Count));
            var poisonUuid = harness.Attempts[2][0].Uuid;
            Assert.Equal(3, harness.Queue.Count);
            Assert.DoesNotContain(GetQueuedEvents(harness.Queue), evt => evt.Uuid == poisonUuid);
            var remaining = GetQueuedEvents(harness.Queue).ToArray();
            for (var i = 0; i < 3; i++)
                harness.Results.Enqueue((true, 200));
            RunCoroutine(harness.Queue.FlushCoroutine());
            Assert.Equal(remaining, harness.Attempts.Skip(3).SelectMany(batch => batch));
            Assert.Empty(GetQueuedEvents(harness.Queue));
        }

        [Fact]
        public void KnownOfflineReplayFlushDoesNotAttemptTransport()
        {
            var harness = new ReplayHarness();
            harness.Enqueue("offline");
            harness.Connected = false;

            RunCoroutine(harness.Queue.FlushCoroutine());

            Assert.Empty(harness.Attempts);
            Assert.Equal(1, harness.Queue.Count);
            harness.Connected = true;
            harness.Results.Enqueue((false, 503));
            RunCoroutine(harness.Queue.FlushCoroutine());
            Assert.Single(harness.Attempts);
            harness.Now = harness.Now.AddSeconds(5);
            harness.Results.Enqueue((true, 200));
            RunCoroutine(harness.Queue.FlushCoroutine());
            Assert.Equal(2, harness.Attempts.Count);
            Assert.Empty(GetQueuedEvents(harness.Queue));
        }

        static List<SnapshotEvent> GetQueuedEvents(ReplayQueue queue)
        {
            var queueField = typeof(ReplayQueue).GetField(
                "_queue",
                BindingFlags.Instance | BindingFlags.NonPublic
            );
            Assert.NotNull(queueField);
            return Assert.IsType<List<SnapshotEvent>>(queueField.GetValue(queue));
        }

        static void RunCoroutine(IEnumerator coroutine)
        {
            while (coroutine.MoveNext())
            {
                if (coroutine.Current is IEnumerator nestedCoroutine)
                {
                    RunCoroutine(nestedCoroutine);
                }
            }
        }

        sealed class ReplayHarness
        {
            public ReplayHarness(int maxQueueSize = 100)
            {
                Queue = new ReplayQueue(
                    new PostHogSessionReplayConfig { FlushAt = 20, MaxQueueSize = maxQueueSize },
                    "test-api-key",
                    "https://example.com",
                    () => "distinct-id",
                    () => "session-id",
                    SendBatch,
                    () => Now,
                    () => Connected
                );
            }

            public ReplayQueue Queue { get; }
            public Queue<(bool Success, int StatusCode)> Results { get; } = new();
            public List<List<SnapshotEvent>> Attempts { get; } = new();
            public DateTime Now { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            public bool Connected { get; set; } = true;
            public Action<List<SnapshotEvent>> OnSend { get; set; }
            public List<bool> PrepareInline { get; } = new();

            public void Enqueue(string screenName)
            {
                Queue.Enqueue(new List<RREvent> { RREvent.CreateMeta(100, 200, screenName, 123L) });
            }

            IEnumerator SendBatch(
                List<SnapshotEvent> batch,
                bool prepareInline,
                Action<bool, int> onComplete
            )
            {
                Attempts.Add(new List<SnapshotEvent>(batch));
                PrepareInline.Add(prepareInline);
                OnSend?.Invoke(batch);
                var result = Results.Dequeue();
                onComplete(result.Success, result.StatusCode);
                yield break;
            }
        }
    }
}
