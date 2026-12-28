using System.Collections.Generic;

namespace PostHogUnity
{
    /// <summary>
    /// Feature flag with metadata in v4 format.
    /// </summary>
    class FeatureFlag
    {
        /// <summary>
        /// Whether the flag is enabled (for boolean flags).
        /// </summary>
        public bool? Enabled { get; set; }

        /// <summary>
        /// Whether evaluation failed and no value is available.
        /// </summary>
        public bool Failed { get; set; }

        /// <summary>
        /// The variant name (for multivariate flags).
        /// </summary>
        public string Variant { get; set; }

        /// <summary>
        /// Whether the record carried a typed value, which can be null.
        /// </summary>
        public bool IsTyped { get; set; }

        /// <summary>
        /// The typed value: bool, string, long, double, dictionary or null.
        /// </summary>
        public object TypedValue { get; set; }

        /// <summary>
        /// Metadata about the flag.
        /// </summary>
        public FeatureFlagMetadata Metadata { get; set; }

        /// <summary>
        /// The reason why the flag has this value.
        /// </summary>
        public FeatureFlagReason Reason { get; set; }

        /// <summary>
        /// Gets the flag value as an object (bool or string variant).
        /// </summary>
        public object GetValue()
        {
            if (Failed)
                return null;

            if (!string.IsNullOrEmpty(Variant))
            {
                return Variant;
            }

            return Enabled ?? false;
        }

        /// <summary>
        /// Parses a feature flag from a JSON dictionary.
        /// </summary>
        public static FeatureFlag FromDictionary(Dictionary<string, object> dict)
        {
            if (dict == null)
                return null;

            var flag = new FeatureFlag
            {
                Failed = dict.TryGetValue("failed", out var failed) && failed is true,
            };

            if (dict.TryGetValue("enabled", out var enabled) && enabled is bool b)
            {
                flag.Enabled = b;
            }

            if (dict.TryGetValue("variant", out var variant))
            {
                flag.Variant = variant?.ToString();
            }

            if (
                dict.TryGetValue("metadata", out var metadata)
                && metadata is Dictionary<string, object> metaDict
            )
            {
                flag.Metadata = FeatureFlagMetadata.FromDictionary(metaDict);
            }

            if (
                dict.TryGetValue("reason", out var reason)
                && reason is Dictionary<string, object> reasonDict
            )
            {
                flag.Reason = FeatureFlagReason.FromDictionary(reasonDict);
            }

            return flag;
        }

        /// <summary>
        /// Converts the flag to a dictionary for serialization.
        /// </summary>
        public Dictionary<string, object> ToDictionary()
        {
            var dict = new Dictionary<string, object>();

            if (Failed)
            {
                dict["failed"] = true;
            }

            // Stored beside "enabled" and "variant", which older SDK versions read.
            if (IsTyped)
            {
                dict["value"] = TypedValue;
            }

            if (Enabled.HasValue)
            {
                dict["enabled"] = Enabled.Value;
            }

            if (!string.IsNullOrEmpty(Variant))
            {
                dict["variant"] = Variant;
            }

            if (Metadata != null)
            {
                dict["metadata"] = Metadata.ToDictionary();
            }

            if (Reason != null)
            {
                dict["reason"] = Reason.ToDictionary();
            }

            return dict;
        }
    }

    /// <summary>
    /// Metadata about a feature flag.
    /// </summary>
    class FeatureFlagMetadata
    {
        /// <summary>
        /// The flag ID in PostHog.
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// The flag version number.
        /// </summary>
        public int Version { get; set; }

        /// <summary>
        /// The payload attached to this flag.
        /// </summary>
        public object Payload { get; set; }

        // Only a typed record carries the members below.
        public string Description { get; set; }
        public bool? HasExperiment { get; set; }
        public long? ConfigVersion { get; set; }
        public string RuleType { get; set; }
        public string RuleId { get; set; }
        public string VariantKey { get; set; }
        public bool? ForcedVariant { get; set; }

        /// <summary>
        /// Parses metadata from a JSON dictionary.
        /// </summary>
        public static FeatureFlagMetadata FromDictionary(Dictionary<string, object> dict)
        {
            if (dict == null)
                return null;

            var metadata = new FeatureFlagMetadata();

            if (dict.TryGetValue("id", out var id))
            {
                if (id is long l)
                {
                    metadata.Id = (int)l;
                }
                else if (id is int i)
                {
                    metadata.Id = i;
                }
                else if (id is double d)
                {
                    metadata.Id = (int)d;
                }
            }

            if (dict.TryGetValue("version", out var version))
            {
                if (version is long l)
                {
                    metadata.Version = (int)l;
                }
                else if (version is int i)
                {
                    metadata.Version = i;
                }
                else if (version is double d)
                {
                    metadata.Version = (int)d;
                }
            }

            if (dict.TryGetValue("payload", out var payload))
            {
                metadata.Payload = payload;
            }

            return metadata;
        }

        /// <summary>
        /// Converts metadata to a dictionary for serialization.
        /// </summary>
        public Dictionary<string, object> ToDictionary()
        {
            var dict = new Dictionary<string, object> { ["id"] = Id, ["version"] = Version };

            AddIfPresent(dict, "payload", Payload);
            AddIfPresent(dict, "description", Description);
            AddIfPresent(dict, "has_experiment", HasExperiment);
            AddIfPresent(dict, "config_version", ConfigVersion);
            AddIfPresent(dict, "rule_type", RuleType);
            AddIfPresent(dict, "rule_id", RuleId);
            AddIfPresent(dict, "variant_key", VariantKey);
            AddIfPresent(dict, "forced_variant", ForcedVariant);

            return dict;
        }

        static void AddIfPresent(Dictionary<string, object> dict, string name, object value)
        {
            if (value != null)
            {
                dict[name] = value;
            }
        }
    }

    /// <summary>
    /// The reason why a feature flag has a particular value.
    /// </summary>
    class FeatureFlagReason
    {
        /// <summary>
        /// A human-readable description of why the flag has this value.
        /// </summary>
        public string Description { get; set; }

        // Only a typed record carries the members below.
        public string Code { get; set; }
        public long? ConditionIndex { get; set; }

        /// <summary>
        /// Parses reason from a JSON dictionary.
        /// </summary>
        public static FeatureFlagReason FromDictionary(Dictionary<string, object> dict)
        {
            if (dict == null)
                return null;

            var reason = new FeatureFlagReason();

            if (dict.TryGetValue("description", out var desc))
            {
                reason.Description = desc?.ToString();
            }

            return reason;
        }

        /// <summary>
        /// Converts reason to a dictionary for serialization.
        /// </summary>
        public Dictionary<string, object> ToDictionary()
        {
            var dict = new Dictionary<string, object> { ["description"] = Description };

            if (Code != null)
            {
                dict["code"] = Code;
            }

            if (ConditionIndex.HasValue)
            {
                dict["condition_index"] = ConditionIndex.Value;
            }

            return dict;
        }
    }
}
