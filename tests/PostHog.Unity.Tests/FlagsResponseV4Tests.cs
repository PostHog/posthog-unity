using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;

namespace PostHogUnity.Tests
{
    public class FlagsResponseV4Tests
    {
        static Dictionary<string, object> Dict(object value) => (Dictionary<string, object>)value;

        static string FixturePath(string name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "feature_flag_rules_v2", name);

        static Dictionary<string, object> Fixture(string name) =>
            JsonSerializer.DeserializeDictionary(File.ReadAllText(FixturePath(name)));

        static IEnumerable<Dictionary<string, object>> Cases(string name) =>
            ((List<object>)Fixture(name)["cases"]).Select(Dict);

        static FlagCache Load(
            string json,
            FlagCache cache = null,
            InMemoryStorageProvider storage = null
        )
        {
            cache ??= new FlagCache(storage ?? new InMemoryStorageProvider());
            cache.Update(
                FeatureFlagsResponse.FromDictionary(JsonSerializer.DeserializeDictionary(json))
            );
            return cache;
        }

        class InMemoryStorageProvider : IStorageProvider
        {
            readonly Dictionary<string, string> _states = new();

            public void Initialize(string basePath) { }

            public void SaveEvent(string id, string jsonData) { }

            public string LoadEvent(string id) => null;

            public void DeleteEvent(string id) { }

            public IReadOnlyList<string> GetEventIds() => new List<string>();

            public int GetEventCount() => 0;

            public void Clear() { }

            public void SaveState(string key, string jsonData) => _states[key] = jsonData;

            public string LoadState(string key) =>
                _states.TryGetValue(key, out var data) ? data : null;

            public void DeleteState(string key) => _states.Remove(key);
        }

        public class TheContractFixtures
        {
            [Fact]
            public void AreUnchanged()
            {
                foreach (var file in Dict(Fixture("SOURCE.json")["files"]))
                {
                    var digest = SHA256.HashData(File.ReadAllBytes(FixturePath(file.Key)));
                    Assert.Equal(
                        Dict(file.Value)["sha256"],
                        Convert.ToHexString(digest).ToLowerInvariant()
                    );
                }
            }

            public static IEnumerable<object[]> ReaderIds() =>
                Cases("readers.json").Select(c => new[] { c["id"] });

            [Theory]
            [MemberData(nameof(ReaderIds))]
            public void ReaderCases(string id)
            {
                var readers = Fixture("readers.json");
                var scenario = ((List<object>)readers["cases"])
                    .Select(Dict)
                    .Single(c => (string)c["id"] == id);
                var body = Dict(Dict(readers["templates"])[(string)scenario["template"]]);
                if (scenario.TryGetValue("remove", out var removed))
                    foreach (string pointer in (List<object>)removed)
                        Edit(body, pointer, (target, name) => target.Remove(name));
                if (scenario.TryGetValue("set", out var set))
                    foreach (var edit in Dict(set))
                        Edit(body, edit.Key, (target, name) => target[name] = edit.Value);

                var expected = Dict(scenario["reader"]);
                var key = (string)expected["requested_key"];
                var cache = new FlagCache(new InMemoryStorageProvider());
                cache.Update(FeatureFlagsResponse.FromDictionary(body));

                switch (expected["error_code"])
                {
                    case "FLAG_NOT_FOUND":
                        Assert.Null(cache.GetFlagDetails(key));
                        break;
                    case "PARSE_ERROR":
                        Assert.Equal(false, cache.GetFlag(key));
                        Assert.Null(cache.GetPayload(key));
                        Assert.False(cache.GetFlagDetails(key).IsTyped);
                        break;
                    case "GENERAL":
                        Assert.True(cache.GetFlagDetails(key).Failed);
                        Assert.Null(cache.GetFlagDetails(key).TypedValue);
                        Assert.Null(cache.GetFlag(key));
                        Assert.Null(cache.GetPayload(key));
                        break;
                    default:
                        Assert.Equal(expected["value"], cache.GetFlag(key));
                        break;
                }
            }

            static void Edit(
                Dictionary<string, object> body,
                string pointer,
                Action<Dictionary<string, object>, string> apply
            )
            {
                var path = pointer.Split('/').Skip(1).ToList();
                var target = path.SkipLast(1).Aggregate(body, (dict, name) => Dict(dict[name]));
                apply(target, path[^1]);
            }

            [Fact]
            public void ValueCases()
            {
                var count = 0;
                foreach (var scenario in Cases("v2_value_evaluation.json"))
                {
                    var expected = Dict(scenario["expected"]);
                    if ((string)expected["status"] != "success")
                        continue;
                    count++;
                    var legacy = Dict(scenario["legacy"]);
                    var value = JsonSerializer.Serialize(expected["value"]);
                    var cache = Load(
                        "{\"flags\":{\"garden\":{\"value\":"
                            + value
                            + ",\"metadata\":{\"id\":401,\"config_version\":2,\"payload\":null}}}}"
                    );

                    Assert.Equal(legacy["value"], cache.GetFlag("garden"));
                    Assert.Equal(
                        legacy["payload"] == null
                            ? null
                            : JsonSerializer.Serialize(legacy["payload"]),
                        cache.GetPayload("garden")
                    );
                }
                Assert.NotEqual(0, count);
            }
        }

        public class TheTypedRecord
        {
            [Theory]
            [InlineData("true", true, "sent")]
            [InlineData("false", false, "sent")]
            [InlineData("null", false, "sent")]
            [InlineData("\"blue\"", "blue", "sent")]
            [InlineData("0", true, "0")]
            [InlineData("0.1234567890123456", true, "0.1234567890123456")]
            [InlineData("9223372036854775808", true, "9.223372036854776E+18")]
            [InlineData(
                "{\"t\":\"\\u0001\\b\\f\\ud83e\\udd94\"}",
                true,
                "{\"t\":\"\\u0001\\b\\f\ud83e\udd94\"}"
            )]
            [InlineData("{\"columns\":[2,null]}", true, "{\"columns\":[2,null]}")]
            public void DerivesValueAndPayload_AlsoAfterRestart(
                string value,
                object expected,
                string payload
            )
            {
                var storage = new InMemoryStorageProvider();
                var cache = Load(
                    "{\"flags\":{\"garden\":{\"value\":"
                        + value
                        + ",\"metadata\":{\"id\":1,\"payload\":\"sent\"}}}}",
                    storage: storage
                );
                var reloaded = new FlagCache(storage);
                reloaded.LoadFromDisk();

                foreach (var actual in new[] { cache, reloaded })
                {
                    Assert.Equal(expected, actual.GetFlag("garden"));
                    Assert.Equal(payload, actual.GetPayload("garden"));
                    Assert.True(actual.GetFlagDetails("garden").IsTyped);
                }
            }

            [Fact]
            public void KeepsReasonAndRuleMetadata_BesideTheOlderMembers()
            {
                var record = JsonSerializer.DeserializeDictionary(
                    "{\"key\":\"another\",\"value\":\"blue\",\"unknown\":1,"
                        + "\"reason\":{\"code\":\"experiment_split\",\"condition_index\":1.0,\"description\":\"Assigned\"},"
                        + "\"metadata\":{\"id\":12.0,\"version\":8,\"config_version\":2,\"description\":\"Layout\","
                        + "\"payload\":\"1\",\"has_experiment\":true,\"rule_type\":\"experiment\",\"rule_id\":\"rule-1\","
                        + "\"variant_key\":\"test\",\"forced_variant\":false,\"experiment_id\":9}}"
                );

                var stored = FlagRecordReader.Read("garden", record).ToDictionary();

                Assert.Equal(
                    new Dictionary<string, object>
                    {
                        ["value"] = "blue",
                        ["enabled"] = true,
                        ["variant"] = "blue",
                        ["reason"] = new Dictionary<string, object>
                        {
                            ["code"] = "experiment_split",
                            ["condition_index"] = 1L,
                            ["description"] = "Assigned",
                        },
                        ["metadata"] = new Dictionary<string, object>
                        {
                            ["id"] = 12,
                            ["version"] = 8,
                            ["config_version"] = 2L,
                            ["description"] = "Layout",
                            ["payload"] = "1",
                            ["has_experiment"] = true,
                            ["rule_type"] = "experiment",
                            ["rule_id"] = "rule-1",
                            ["variant_key"] = "test",
                            ["forced_variant"] = false,
                        },
                    },
                    stored
                );
            }

            [Theory]
            [InlineData("null")]
            [InlineData("\"on\"")]
            [InlineData("[]")]
            [InlineData("{\"value\":[1]}")]
            [InlineData("{\"value\":1e400}")]
            [InlineData("{\"value\":true,\"key\":1}")]
            [InlineData("{\"value\":true,\"failed\":\"no\"}")]
            [InlineData("{\"value\":true,\"reason\":\"text\"}")]
            [InlineData("{\"value\":true,\"reason\":{\"code\":1}}")]
            [InlineData("{\"value\":true,\"reason\":{\"condition_index\":0.5}}")]
            [InlineData("{\"value\":true,\"reason\":{\"description\":false}}")]
            [InlineData("{\"value\":true,\"metadata\":[]}")]
            [InlineData("{\"value\":true,\"metadata\":{\"id\":\"1\"}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"version\":1.5}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"description\":1}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"has_experiment\":1}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"config_version\":\"2\"}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"rule_type\":1}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"rule_id\":1}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"variant_key\":1}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"forced_variant\":\"yes\"}}")]
            [InlineData("{\"value\":true,\"metadata\":{\"experiment_id\":\"9\"}}")]
            public void WithWrongFieldType_ReadsAsDisabledWithoutAffectingOthers(string record)
            {
                var cache = Load(
                    "{\"flags\":{\"garden\":" + record + ",\"sibling\":{\"value\":\"blue\"}}}"
                );

                Assert.Equal(false, cache.GetFlag("garden"));
                Assert.Equal("blue", cache.GetFlag("sibling"));
            }

            [Fact]
            public void OnPartialResponse_OnlyFailedRecordKeepsCachedValue()
            {
                const string blue = "{\"value\":\"blue\",\"metadata\":{\"payload\":\"1\"}}";
                var cache = Load(
                    $"{{\"flags\":{{\"failed\":{blue},\"unreadable\":{blue},\"list\":{blue},\"absent\":{blue}}}}}"
                );
                Load(
                    "{\"errorsWhileComputingFlags\":true,\"flags\":{\"failed\":{\"value\":\"red\",\"failed\":true},\"unreadable\":{\"value\":[]},\"list\":[]}}",
                    cache
                );

                Assert.Equal("blue", cache.GetFlag("failed"));
                Assert.Equal("1", cache.GetPayload("failed"));
                Assert.Equal(false, cache.GetFlag("unreadable"));
                Assert.Null(cache.GetPayload("unreadable"));
                Assert.Equal(false, cache.GetFlag("list"));
                Assert.Equal("blue", cache.GetFlag("absent"));
            }

            [Theory]
            [InlineData("{\"flags\":{\"a\":{\"value\":null}}}", false)]
            [InlineData("{\"flags\":{\"a\":{\"value\":[]}}}", false)]
            [InlineData("{\"flags\":{}}", false)]
            [InlineData("{\"flags\":{\"a\":{\"value\":1},\"b\":{\"enabled\":true}}}", true)]
            [InlineData("{\"featureFlags\":{\"a\":true}}", true)]
            public void IsToldApartFromOlderRecords(string json, bool hasUntypedFlags)
            {
                var response = FeatureFlagsResponse.FromDictionary(
                    JsonSerializer.DeserializeDictionary(json)
                );

                Assert.Equal(hasUntypedFlags, response.HasUntypedFlags);
            }

            [Fact]
            public void OlderRecord_IgnoresRuleContext()
            {
                var cache = Load(
                    "{\"flags\":{\"garden\":{\"enabled\":true,\"variant\":\"blue\",\"metadata\":{\"id\":1,\"rule_type\":7,\"payload\":\"1\"}}}}"
                );

                Assert.Equal("blue", cache.GetFlag("garden"));
                Assert.Equal("1", cache.GetPayload("garden"));
                Assert.False(cache.GetFlagDetails("garden").IsTyped);
            }
        }

        [Fact]
        public void TheRequestUrl_AsksForVersion4()
        {
            Assert.Equal(
                "https://us.i.posthog.com/flags/?v=4",
                NetworkClient.FlagsUrl("https://us.i.posthog.com/")
            );
        }

        [Fact]
        public void ANumberPayload_IsReadTheSameInEveryCulture()
        {
            var culture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                var cache = Load("{\"flags\":{\"garden\":{\"value\":1.25}}}");
                var json = new PostHogFeatureFlag(
                    "garden",
                    true,
                    cache.GetPayload("garden")
                ).GetPayloadJson();

                Assert.Equal(1.25, json.GetDouble());
                Assert.Equal(1.25f, json.GetFloat());
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        }

        public class TheFlagCalledEvent
        {
            [Fact]
            public void IsTheSameForTypedAndOlderRecords()
            {
                var typed = Capture(
                    "\"value\":\"blue\"",
                    ",\"config_version\":2,\"rule_id\":\"r\""
                );
                var older = Capture("\"enabled\":true,\"variant\":\"blue\"", "");

                Assert.Equal("blue", typed["$feature_flag_response"]);
                Assert.Equal("Matched", typed["$feature_flag_reason"]);
                Assert.Equal(older, typed);
            }

            static Dictionary<string, object> Capture(string value, string metadata)
            {
                Dictionary<string, object> captured = null;
                var config = new PostHogConfig { ApiKey = "test" };
                var manager = new FeatureFlagManager(
                    config,
                    new InMemoryStorageProvider(),
                    new NetworkClient(config),
                    () => "user",
                    () => "anon",
                    () => new Dictionary<string, string>(),
                    (_, properties) => captured = properties
                );
                var json =
                    "{\"requestId\":\"request\",\"flags\":{\"garden\":{"
                    + value
                    + ",\"reason\":{\"code\":\"condition_match\",\"condition_index\":0,\"description\":\"Matched\"},"
                    + "\"metadata\":{\"id\":5,\"version\":3"
                    + metadata
                    + "}}}}";
                typeof(FeatureFlagManager)
                    .GetMethod("OnFetchComplete", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(manager, new object[] { json, 200, null, 0L });
                manager.TrackFlagCalled("garden", manager.GetFlag("garden"));
                return captured;
            }
        }
    }
}
