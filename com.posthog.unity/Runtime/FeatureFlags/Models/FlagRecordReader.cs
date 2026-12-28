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
        /// Reads a typed record. A record with a known field of the wrong JSON type can't be
        /// read and becomes a disabled flag, so that it doesn't affect the other flags.
        /// </summary>
        public static FeatureFlag Read(string key, object record)
        {
            try
            {
                return ReadRecord(
                    record as Dictionary<string, object> ?? throw WrongType("record")
                );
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
            Field<string>(record, "key");
            var failed = Field<bool?>(record, "failed") ?? false;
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
                Enabled = value is not (null or false),
                Variant = value as string,
                Metadata = ReadMetadata(
                    Field<Dictionary<string, object>>(record, "metadata"),
                    value,
                    failed
                ),
                Reason = ReadReason(Field<Dictionary<string, object>>(record, "reason")),
            };
        }

        static FeatureFlagMetadata ReadMetadata(
            Dictionary<string, object> metadata,
            object value,
            bool failed
        )
        {
            // A number or object value is its own payload, and one sent beside it is ignored.
            var ownPayload = value is null or bool or string
                ? null
                : JsonSerializer.Serialize(value);
            if (metadata == null)
                return ownPayload == null ? null : new FeatureFlagMetadata { Payload = ownPayload };

            Integer(metadata, "experiment_id");
            return new FeatureFlagMetadata
            {
                Id = (int)(Integer(metadata, "id") ?? 0),
                Version = (int)(Integer(metadata, "version") ?? 0),
                Payload = failed ? null : ownPayload ?? Field<object>(metadata, "payload"),
                Description = Field<string>(metadata, "description"),
                HasExperiment = Field<bool?>(metadata, "has_experiment"),
                ConfigVersion = Integer(metadata, "config_version"),
                RuleType = Field<string>(metadata, "rule_type"),
                RuleId = Field<string>(metadata, "rule_id"),
                VariantKey = Field<string>(metadata, "variant_key"),
                ForcedVariant = Field<bool?>(metadata, "forced_variant"),
            };
        }

        static FeatureFlagReason ReadReason(Dictionary<string, object> reason) =>
            reason == null
                ? null
                : new FeatureFlagReason
                {
                    Code = Field<string>(reason, "code"),
                    ConditionIndex = Integer(reason, "condition_index"),
                    Description = Field<string>(reason, "description"),
                };

        // JSON has one number type, so an integral number such as 2.0 is an integer.
        static long? Integer(Dictionary<string, object> dict, string name) =>
            Field<object>(dict, name) switch
            {
                null => null,
                long number => number,
                double number when number % 1 == 0 => (long)number,
                _ => throw WrongType(name),
            };

        // An absent field and a null field mean the same.
        static T Field<T>(Dictionary<string, object> dict, string name)
        {
            dict.TryGetValue(name, out var value);
            return value switch
            {
                null => default,
                T typed => typed,
                _ => throw WrongType(name),
            };
        }

        static FormatException WrongType(string name) => new($"{name} has the wrong type");
    }
}
