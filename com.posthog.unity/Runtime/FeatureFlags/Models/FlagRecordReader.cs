using System;
using System.Collections.Generic;

namespace PostHogUnity
{
    /// <summary>
    /// Reads a typed flag record of a <c>/flags/?v=4</c> response.
    /// </summary>
    /// <remarks>
    /// A typed record carries one <c>value</c> (boolean, string, number, object or null)
    /// instead of <c>enabled</c> and <c>variant</c>. The getters and events read those, so
    /// they are derived from the value.
    /// </remarks>
    static class FlagRecordReader
    {
        /// <summary>
        /// Whether a record is typed. A null <c>value</c> is a typed value.
        /// </summary>
        public static bool IsTyped(Dictionary<string, object> record) =>
            record.ContainsKey("value");

        /// <summary>
        /// Reads a typed record. A record with a known field of the wrong JSON type can't be
        /// read and becomes a disabled flag, so that it doesn't affect the other flags.
        /// </summary>
        public static FeatureFlag Read(string key, Dictionary<string, object> record)
        {
            try
            {
                return ReadRecord(record);
            }
            catch (FormatException ex)
            {
                PostHogLogger.Warning($"Could not read feature flag '{key}': {ex.Message}");
                return new FeatureFlag { Enabled = false };
            }
        }

        static FeatureFlag ReadRecord(Dictionary<string, object> record)
        {
            // The flag key is the record's map key. A string "key" that differs is ignored.
            Text(record, "key");
            var failed = Bool(record, "failed") ?? false;
            var value = record["value"];
            if (
                value is List<object>
                || value is double number && (double.IsNaN(number) || double.IsInfinity(number))
            )
                throw WrongType("value");
            if (failed)
                value = null;

            return new FeatureFlag
            {
                IsTyped = true,
                TypedValue = value,
                Failed = failed,
                Enabled = value != null && !(value is false),
                Variant = value as string,
                Metadata = ReadMetadata(Object(record, "metadata"), value, failed),
                Reason = ReadReason(Object(record, "reason")),
            };
        }

        static FeatureFlagMetadata ReadMetadata(
            Dictionary<string, object> metadata,
            object value,
            bool failed
        )
        {
            // A number or object value is its own payload, and one sent beside it is ignored.
            var isPayload = value != null && !(value is bool) && !(value is string);
            if (metadata == null)
                return isPayload
                    ? new FeatureFlagMetadata { Payload = JsonSerializer.Serialize(value) }
                    : null;

            Integer(metadata, "experiment_id");
            metadata.TryGetValue("payload", out var sentPayload);
            return new FeatureFlagMetadata
            {
                Id = (int)(Integer(metadata, "id") ?? 0),
                Version = (int)(Integer(metadata, "version") ?? 0),
                Payload =
                    failed ? null
                    : isPayload ? JsonSerializer.Serialize(value)
                    : sentPayload,
                Description = Text(metadata, "description"),
                HasExperiment = Bool(metadata, "has_experiment"),
                ConfigVersion = Integer(metadata, "config_version"),
                RuleType = Text(metadata, "rule_type"),
                RuleId = Text(metadata, "rule_id"),
                VariantKey = Text(metadata, "variant_key"),
                ForcedVariant = Bool(metadata, "forced_variant"),
            };
        }

        static FeatureFlagReason ReadReason(Dictionary<string, object> reason) =>
            reason == null
                ? null
                : new FeatureFlagReason
                {
                    Code = Text(reason, "code"),
                    ConditionIndex = Integer(reason, "condition_index"),
                    Description = Text(reason, "description"),
                };

        static string Text(Dictionary<string, object> dict, string name) =>
            Field(dict, name) switch
            {
                null => null,
                string text => text,
                _ => throw WrongType(name),
            };

        static bool? Bool(Dictionary<string, object> dict, string name) =>
            Field(dict, name) switch
            {
                null => null,
                bool flag => flag,
                _ => throw WrongType(name),
            };

        static Dictionary<string, object> Object(Dictionary<string, object> dict, string name) =>
            Field(dict, name) switch
            {
                null => null,
                Dictionary<string, object> value => value,
                _ => throw WrongType(name),
            };

        // JSON has one number type, so an integral number such as 2.0 is an integer.
        static long? Integer(Dictionary<string, object> dict, string name) =>
            Field(dict, name) switch
            {
                null => null,
                long number => number,
                double number when number % 1 == 0 => (long)number,
                _ => throw WrongType(name),
            };

        // An absent field and a null field mean the same.
        static object Field(Dictionary<string, object> dict, string name) =>
            dict.TryGetValue(name, out var value) ? value : null;

        static FormatException WrongType(string name) => new($"{name} has the wrong type");
    }
}
