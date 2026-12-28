using PostHogUnity;

namespace PostHogUnity.Tests
{
    public class FlagCacheTests
    {
        /// <summary>
        /// In-memory storage provider for testing.
        /// </summary>
        internal class InMemoryStorageProvider : IStorageProvider
        {
            readonly Dictionary<string, string> _events = new();
            readonly Dictionary<string, string> _states = new();
            readonly List<string> _eventIds = new();

            public void Initialize(string basePath) { }

            public void SaveEvent(string id, string jsonData)
            {
                if (!_events.ContainsKey(id))
                {
                    _eventIds.Add(id);
                }
                _events[id] = jsonData;
            }

            public string LoadEvent(string id)
            {
                return _events.TryGetValue(id, out var data) ? data : null;
            }

            public void DeleteEvent(string id)
            {
                _events.Remove(id);
                _eventIds.Remove(id);
            }

            public IReadOnlyList<string> GetEventIds() => _eventIds.AsReadOnly();

            public int GetEventCount() => _eventIds.Count;

            public void Clear()
            {
                _events.Clear();
                _eventIds.Clear();
            }

            public void SaveState(string key, string jsonData)
            {
                _states[key] = jsonData;
            }

            public string LoadState(string key)
            {
                return _states.TryGetValue(key, out var data) ? data : null;
            }

            public void DeleteState(string key)
            {
                _states.Remove(key);
            }
        }

        public class TheConstructor
        {
            [Fact]
            public void InitializesWithEmptyState()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                Assert.False(cache.IsLoaded);
                Assert.Null(cache.RequestId);
                Assert.Null(cache.EvaluatedAt);
            }
        }

        public class TheLoadFromDiskMethod
        {
            [Fact]
            public void WithNoSavedData_DoesNotCrash()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                var ex = Record.Exception(() => cache.LoadFromDisk());

                Assert.Null(ex);
                Assert.False(cache.IsLoaded);
            }

            [Fact]
            public void WithSavedData_LoadsFlags()
            {
                var storage = new InMemoryStorageProvider();
                var json = JsonSerializer.Serialize(
                    new Dictionary<string, object>
                    {
                        ["featureFlags"] = new Dictionary<string, object>
                        {
                            ["flag1"] = true,
                            ["flag2"] = "variant",
                        },
                        ["requestId"] = "test-id",
                        ["evaluatedAt"] = 1700000000L,
                    }
                );
                storage.SaveState("feature_flags", json);
                var cache = new FlagCache(storage);

                cache.LoadFromDisk();

                Assert.True(cache.IsLoaded);
                Assert.Equal(true, cache.GetFlag("flag1"));
                Assert.Equal("variant", cache.GetFlag("flag2"));
                Assert.Equal("test-id", cache.RequestId);
                Assert.Equal(1700000000L, cache.EvaluatedAt);
            }

            [Fact]
            public void WithInvalidJson_DoesNotCrash()
            {
                var storage = new InMemoryStorageProvider();
                storage.SaveState("feature_flags", "invalid json {{{");
                var cache = new FlagCache(storage);

                var ex = Record.Exception(() => cache.LoadFromDisk());

                Assert.Null(ex);
                Assert.False(cache.IsLoaded);
            }
        }

        public class TheUpdateMethod
        {
            [Theory]
            [InlineData(true)]
            [InlineData(false)]
            [InlineData(null)]
            public void FailedDetails_DoNotServeValuesPayloadsOrFlatMirrors(bool? errors)
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                var dict = JsonSerializer.DeserializeDictionary(
                    "{\"flags\":{\"failed\":{\"enabled\":false,\"variant\":\"placeholder\",\"failed\":true,\"metadata\":{\"payload\":\"bad\"}},\"disabled\":{\"enabled\":false,\"failed\":false},\"healthy\":{\"enabled\":true}},\"featureFlags\":{\"failed\":\"mirror\"},\"featureFlagPayloads\":{\"failed\":\"mirror-payload\"}}"
                );
                if (errors.HasValue)
                    dict["errorsWhileComputingFlags"] = errors.Value;

                cache.Update(FeatureFlagsResponse.FromDictionary(dict));
                var reloaded = new FlagCache(storage);
                reloaded.LoadFromDisk();

                foreach (var actual in new[] { cache, reloaded })
                {
                    Assert.Null(actual.GetFlag("failed"));
                    Assert.Null(actual.GetPayload("failed"));
                    Assert.DoesNotContain("failed", actual.GetAllFlagKeys());
                    Assert.Equal(false, actual.GetFlag("disabled"));
                    Assert.Equal(true, actual.GetFlag("healthy"));
                    Assert.Equal(2, actual.GetAllFlagKeys().Count);
                    Assert.NotNull(actual.GetFlagDetails("failed"));
                }
            }

            [Theory]
            [InlineData(true)]
            [InlineData(false)]
            [InlineData(null)]
            public void Refresh_RetainsSuccessfulPairsOnlyForResponseWideErrors(bool? errors)
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    FeatureFlagsResponse.FromDictionary(
                        JsonSerializer.DeserializeDictionary(
                            "{\"flags\":{\"variant\":{\"variant\":\"blue\",\"metadata\":{\"payload\":\"local\"}}},\"featureFlags\":{\"enabled\":true,\"disabled\":false,\"removed\":true},\"featureFlagPayloads\":{\"enabled\":\"enabled-payload\",\"disabled\":\"disabled-payload\"}}"
                        )
                    )
                );
                var dict = JsonSerializer.DeserializeDictionary(
                    "{\"flags\":{\"variant\":{\"enabled\":false,\"failed\":true},\"enabled\":{\"enabled\":false,\"failed\":true},\"disabled\":{\"enabled\":false,\"failed\":true},\"fresh\":{\"enabled\":false}},\"featureFlags\":{\"enabled\":false},\"featureFlagPayloads\":{\"enabled\":\"bad\"}}"
                );
                if (errors.HasValue)
                    dict["errorsWhileComputingFlags"] = errors.Value;

                cache.Update(FeatureFlagsResponse.FromDictionary(dict));
                var reloaded = new FlagCache(storage);
                reloaded.LoadFromDisk();

                foreach (var actual in new[] { cache, reloaded })
                {
                    Assert.Equal(false, actual.GetFlag("fresh"));
                    if (errors == true)
                    {
                        Assert.Equal("blue", actual.GetFlag("variant"));
                        Assert.Equal("local", actual.GetPayload("variant"));
                        Assert.Equal(true, actual.GetFlag("enabled"));
                        Assert.Equal("enabled-payload", actual.GetPayload("enabled"));
                        Assert.Equal(false, actual.GetFlag("disabled"));
                        Assert.Equal("disabled-payload", actual.GetPayload("disabled"));
                        Assert.Equal(true, actual.GetFlag("removed"));
                    }
                    else
                    {
                        Assert.Null(actual.GetFlag("variant"));
                        Assert.Null(actual.GetPayload("variant"));
                        Assert.Null(actual.GetFlag("enabled"));
                        Assert.Null(actual.GetPayload("enabled"));
                        Assert.Null(actual.GetFlag("disabled"));
                        Assert.Null(actual.GetPayload("disabled"));
                        Assert.Null(actual.GetFlag("removed"));
                    }
                }
            }

            [Fact]
            public void AllFailedDetails_HaveNoServedKeys()
            {
                var cache = new FlagCache(new InMemoryStorageProvider());
                cache.Update(
                    FeatureFlagsResponse.FromDictionary(
                        JsonSerializer.DeserializeDictionary(
                            "{\"flags\":{\"checkout\":{\"enabled\":false,\"failed\":true,\"metadata\":{\"payload\":\"bad\"}}}}"
                        )
                    )
                );

                Assert.Empty(cache.GetAllFlagKeys());
                Assert.Null(cache.GetFlag("checkout"));
                Assert.Null(cache.GetPayload("checkout"));
            }

            [Fact]
            public void ErroredRefresh_HealthyUpdatesReplacePreviousValuesAndPayloads()
            {
                var cache = new FlagCache(new InMemoryStorageProvider());
                cache.Update(
                    FeatureFlagsResponse.FromDictionary(
                        JsonSerializer.DeserializeDictionary(
                            "{\"flags\":{\"flat-update\":{\"variant\":\"old\",\"metadata\":{\"payload\":\"old\"}}},\"featureFlags\":{\"detailed-update\":true},\"featureFlagPayloads\":{\"detailed-update\":\"old\"}}"
                        )
                    )
                );
                cache.Update(
                    FeatureFlagsResponse.FromDictionary(
                        JsonSerializer.DeserializeDictionary(
                            "{\"errorsWhileComputingFlags\":true,\"flags\":{\"detailed-update\":{\"enabled\":false}},\"featureFlags\":{\"flat-update\":false}}"
                        )
                    )
                );

                Assert.Equal(false, cache.GetFlag("flat-update"));
                Assert.Equal(false, cache.GetFlag("detailed-update"));
                Assert.Null(cache.GetPayload("flat-update"));
                Assert.Null(cache.GetPayload("detailed-update"));
                Assert.Null(cache.GetFlagDetails("flat-update"));
            }

            [Fact]
            public void WithResponse_UpdatesCache()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                var response = new FeatureFlagsResponse
                {
                    FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                    RequestId = "req-123",
                };

                cache.Update(response);

                Assert.True(cache.IsLoaded);
                Assert.Equal(true, cache.GetFlag("flag"));
                Assert.Equal("req-123", cache.RequestId);
            }

            [Fact]
            public void WithNull_DoesNothing()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                cache.Update(null);

                Assert.False(cache.IsLoaded);
            }

            [Fact]
            public void QuotaLimitedOnOtherResources_KeepsFlags()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["v3"] = true },
                        QuotaLimited = new List<string> { "recordings" },
                    }
                );

                Assert.True(cache.IsLoaded);
                Assert.Equal(true, cache.GetFlag("v3"));
            }

            [Fact]
            public void QuotaLimited_ClearsFlagsAndPayloadsFromMemoryAndDisk()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["v3"] = true },
                        FeatureFlagPayloads = new Dictionary<string, object> { ["v3"] = "payload" },
                        Flags = new Dictionary<string, FeatureFlag>
                        {
                            ["v4"] = new FeatureFlag
                            {
                                Enabled = true,
                                Metadata = new FeatureFlagMetadata { Payload = "v4-payload" },
                            },
                        },
                    }
                );
                Assert.Equal(true, cache.GetFlag("v3"));
                Assert.Equal(true, cache.GetFlag("v4"));

                cache.Update(
                    new FeatureFlagsResponse { QuotaLimited = new List<string> { "feature_flags" } }
                );
                var reloaded = new FlagCache(storage);
                reloaded.LoadFromDisk();

                foreach (var actual in new[] { cache, reloaded })
                {
                    Assert.True(actual.IsLoaded);
                    Assert.Empty(actual.GetAllFlagKeys());
                    Assert.Null(actual.GetFlag("v3"));
                    Assert.Null(actual.GetFlag("v4"));
                    Assert.Null(actual.GetPayload("v3"));
                    Assert.Null(actual.GetPayload("v4"));
                    Assert.Null(actual.GetFlagDetails("v4"));
                }
            }

            [Fact]
            public void SavesToDisk()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                var response = new FeatureFlagsResponse
                {
                    FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                };

                cache.Update(response);

                var savedData = storage.LoadState("feature_flags");
                Assert.NotNull(savedData);
                using var saved = System.Text.Json.JsonDocument.Parse(savedData);
                Assert.True(
                    saved.RootElement.GetProperty("featureFlags").GetProperty("flag").GetBoolean()
                );
                var reloaded = new FlagCache(storage);
                reloaded.LoadFromDisk();
                Assert.True(reloaded.IsLoaded);
                Assert.Equal(true, reloaded.GetFlag("flag"));
            }

            [Fact]
            public void WithV4Flags_UpdatesCache()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                var response = new FeatureFlagsResponse
                {
                    Flags = new Dictionary<string, FeatureFlag>
                    {
                        ["v4-flag"] = new FeatureFlag
                        {
                            Enabled = true,
                            Variant = "control",
                            Metadata = new FeatureFlagMetadata
                            {
                                Id = 1,
                                Version = 2,
                                Payload = "test-payload",
                            },
                        },
                    },
                };

                cache.Update(response);

                Assert.Equal("control", cache.GetFlag("v4-flag"));
                Assert.Equal("test-payload", cache.GetPayload("v4-flag"));
            }
        }

        public class TheClearMethod
        {
            [Fact]
            public void ClearsAllData()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                        RequestId = "test",
                        EvaluatedAt = 123L,
                    }
                );

                cache.Clear();

                Assert.False(cache.IsLoaded);
                Assert.Null(cache.GetFlag("flag"));
                Assert.Null(cache.RequestId);
                Assert.Null(cache.EvaluatedAt);
            }

            [Fact]
            public void DeletesFromDisk()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                    }
                );

                cache.Clear();

                Assert.Null(storage.LoadState("feature_flags"));
            }
        }

        public class TheGetFlagMethod
        {
            [Fact]
            public void WithExistingFlag_ReturnsValue()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object>
                        {
                            ["bool-flag"] = true,
                            ["variant-flag"] = "control",
                        },
                    }
                );

                Assert.Equal(true, cache.GetFlag("bool-flag"));
                Assert.Equal("control", cache.GetFlag("variant-flag"));
            }

            [Fact]
            public void WithNonExistingFlag_ReturnsNull()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                    }
                );

                Assert.Null(cache.GetFlag("nonexistent"));
            }

            [Fact]
            public void WithNullKey_ReturnsNull()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                Assert.Null(cache.GetFlag(null));
            }

            [Fact]
            public void WithEmptyKey_ReturnsNull()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                Assert.Null(cache.GetFlag(""));
            }

            [Fact]
            public void PrefersV4FormatOverV3()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                        Flags = new Dictionary<string, FeatureFlag>
                        {
                            ["flag"] = new FeatureFlag { Variant = "v4-variant" },
                        },
                    }
                );

                // V4 takes precedence
                Assert.Equal("v4-variant", cache.GetFlag("flag"));
            }
        }

        public class TheGetPayloadMethod
        {
            [Fact]
            public void WithV3Payload_ReturnsPayload()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                        FeatureFlagPayloads = new Dictionary<string, object>
                        {
                            ["flag"] = "{\"key\": \"value\"}",
                        },
                    }
                );

                Assert.Equal("{\"key\": \"value\"}", cache.GetPayload("flag"));
            }

            [Fact]
            public void WithV4Payload_ReturnsPayload()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        Flags = new Dictionary<string, FeatureFlag>
                        {
                            ["flag"] = new FeatureFlag
                            {
                                Enabled = true,
                                Metadata = new FeatureFlagMetadata
                                {
                                    Payload = new Dictionary<string, object> { ["key"] = "value" },
                                },
                            },
                        },
                    }
                );

                var payload = Assert.IsType<Dictionary<string, object>>(cache.GetPayload("flag"));
                Assert.Equal("value", payload["key"]);
            }

            [Fact]
            public void WithNoPayload_ReturnsNull()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                    }
                );

                Assert.Null(cache.GetPayload("flag"));
            }

            [Fact]
            public void WithNullKey_ReturnsNull()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                Assert.Null(cache.GetPayload(null));
            }
        }

        public class TheGetFlagDetailsMethod
        {
            [Fact]
            public void WithV4Flag_ReturnsDetails()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        Flags = new Dictionary<string, FeatureFlag>
                        {
                            ["flag"] = new FeatureFlag
                            {
                                Enabled = true,
                                Variant = "control",
                                Metadata = new FeatureFlagMetadata { Id = 1, Version = 2 },
                                Reason = new FeatureFlagReason { Description = "Matched rule" },
                            },
                        },
                    }
                );

                var details = cache.GetFlagDetails("flag");

                Assert.NotNull(details);
                Assert.True(details.Enabled);
                Assert.Equal("control", details.Variant);
                Assert.Equal(1, details.Metadata.Id);
                Assert.Equal("Matched rule", details.Reason.Description);
            }

            [Fact]
            public void WithV3OnlyFlag_ReturnsNull()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                    }
                );

                Assert.Null(cache.GetFlagDetails("flag"));
            }

            [Fact]
            public void WithNullKey_ReturnsNull()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                Assert.Null(cache.GetFlagDetails(null));
            }
        }

        public class TheGetAllFlagKeysMethod
        {
            [Fact]
            public void ReturnsAllKeys()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object>
                        {
                            ["v3-flag-1"] = true,
                            ["v3-flag-2"] = "variant",
                        },
                        Flags = new Dictionary<string, FeatureFlag>
                        {
                            ["v4-flag"] = new FeatureFlag { Enabled = true },
                        },
                    }
                );

                var keys = cache.GetAllFlagKeys();

                Assert.Equal(3, keys.Count);
                Assert.Contains("v3-flag-1", keys);
                Assert.Contains("v3-flag-2", keys);
                Assert.Contains("v4-flag", keys);
            }

            [Fact]
            public void DeduplicatesKeys()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                cache.Update(
                    new FeatureFlagsResponse
                    {
                        FeatureFlags = new Dictionary<string, object> { ["flag"] = true },
                        Flags = new Dictionary<string, FeatureFlag>
                        {
                            ["flag"] = new FeatureFlag { Enabled = true },
                        },
                    }
                );

                var keys = cache.GetAllFlagKeys();

                Assert.Single(keys);
                Assert.Equal("flag", keys[0]);
            }

            [Fact]
            public void WithEmptyCache_ReturnsEmptyList()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);

                var keys = cache.GetAllFlagKeys();

                Assert.Empty(keys);
            }
        }

        public class ThreadSafety
        {
            [Fact]
            public void ConcurrentReadsAndWrites_DoNotCorruptData()
            {
                var storage = new InMemoryStorageProvider();
                var cache = new FlagCache(storage);
                var tasks = new List<Task>();

                // Writers
                for (int i = 0; i < 5; i++)
                {
                    int id = i;
                    tasks.Add(
                        Task.Run(() =>
                        {
                            for (int j = 0; j < 100; j++)
                            {
                                cache.Update(
                                    new FeatureFlagsResponse
                                    {
                                        FeatureFlags = new Dictionary<string, object>
                                        {
                                            [$"flag-{id}-{j}"] = true,
                                        },
                                    }
                                );
                            }
                        })
                    );
                }

                // Readers
                for (int i = 0; i < 5; i++)
                {
                    tasks.Add(
                        Task.Run(() =>
                        {
                            for (int j = 0; j < 100; j++)
                            {
                                cache.GetFlag("flag-1-1");
                                cache.GetPayload("flag-1-1");
                                var keys = cache.GetAllFlagKeys();
                                Assert.InRange(keys.Count, 0, 1);
                            }
                        })
                    );
                }

                var ex = Record.Exception(() => Task.WaitAll(tasks.ToArray()));

                Assert.Null(ex);
                Assert.True(cache.IsLoaded);
                var finalKey = Assert.Single(cache.GetAllFlagKeys());
                Assert.Matches(@"^flag-[0-4]-99$", finalKey);
                Assert.Equal(true, cache.GetFlag(finalKey));
            }
        }
    }
}
