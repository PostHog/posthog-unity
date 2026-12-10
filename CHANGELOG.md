# Changelog

## 1.1.2

### Patch Changes

- 746f2a9: Fix the release workflow so pending changesets are applied and released. Releases after 1.1.1 finished without bumping the version, so the fixes in this release were not published until now.
- d90917a: Preserve analytics and session replay events across transient ingestion failures, safely handle oversized payloads, and prevent in-flight queue replacements from being acknowledged as sent. Drop analytics events that fail serialization without throwing or evicting existing queued events.
- db001d8: Treat failed feature flag evaluations as missing values, honor caller defaults, and report evaluation failures without exposing placeholder values or payloads. Preserve successful cached flags on response-wide evaluation errors while replacing them on complete nonerrored refreshes.
- db68d46: Fix upside-down session replay screenshots on graphics APIs whose texture UV coordinates start at the bottom, such as OpenGL ES, by avoiding an unnecessary vertical flip. Readbacks on top-origin APIs such as Metal, Vulkan, and Direct3D remain corrected, with the required flip now performed on the GPU during the downscale blit instead of per-pixel on the CPU.
- 1b2eda7: Only clear cached feature flags when a `/flags` response's `quotaLimited` list contains `feature_flags`. The list names every resource whose quota is spent, so a response limited only on `recordings` used to wipe all flags.
- 9c335e7: Reduce session replay frame hitches by encoding screenshots to JPEG and base64 on a worker thread, and by serializing and gzipping replay batches on a worker thread instead of the main thread.
- 367c1da: Test the release workflow with a GitHub App token limited to `contents: write`, a checkout that doesn't keep credentials, and a tag push that passes the token only to that step. The SDK itself doesn't change.
- c800274: Serialize numeric NaN and infinities as JSON null so queued analytics events retain neighboring properties and array positions and can flush safely.

## 1.1.1

### Patch Changes

- 8e372a5: Replace placeholder ErrorTracking asset GUIDs to prevent collisions with other Unity packages.

## 1.1.0

### Minor Changes

- 0639b2e: Add a beforeSend callback for modifying or dropping fully enriched events.

## 1.0.5

### Patch Changes

- 4909c8a: Retry remote feature flag requests after transient 502 and 504 responses.

## 1.0.4

### Patch Changes

- cef6044: Fall back to uncompressed replay uploads when local gzip compression fails.

## 1.0.3

### Patch Changes

- 3aac6bc: Retry feature flag requests after transient network errors only. The feature flag request retry count defaults to 1 and can be set to 0 to disable retries.

## 1.0.2

### Patch Changes

- 90f44a2: Reset feature flag called tracking on shutdown.

## 1.0.1

### Patch Changes

- ecbab8b: Send the SDK User-Agent header on PostHog API requests.

## 1.0.0

### Major Changes

- 3de4a5e: Release PostHog Unity SDK 1.0.0.

## 0.2.5

### Patch Changes

- 098fe6b: update license

## 0.2.4

### Patch Changes

- b2c5925: update license files and add source headers

## 0.2.3

### Patch Changes

- 92616a6: Skip manual SDK setup instead of throwing when the configuration or API key is missing or blank.

## 0.2.2

### Patch Changes

- c601c5c: Align Unity error tracking exception payloads with other PostHog SDKs and improve Unity/WebGL exception integration handling.

## 0.2.1

### Patch Changes

- 4580627: Default the PostHog host when configured as null or empty.

## 0.2.0

### Minor Changes

- f9e403f: Align Unity session handling with other client-side SDKs by using memory-only sessions.

### Patch Changes

- 69e05ec: Remove `config=true` from the feature flags endpoint.

## 0.1.1

### Patch Changes

- ae76654: Test release process

## 0.1.0

### Minor Changes

- **Event Capture**: Capture custom events with properties
- **Screen Tracking**: Track screen/scene views
- **User Identification**: Identify users with `IdentifyAsync` and reset with `ResetAsync`
- **Groups**: Associate users with companies/teams for group analytics
- **Super Properties**: Register properties sent with every event
- **Feature Flags**: Full support for feature flags with variants and payloads
  - `GetFeatureFlag()` returns a fluent `PostHogFeatureFlag` object
  - `IsFeatureEnabled()` for simple boolean checks
  - `GetPayload<T>()` for typed payload deserialization
  - `GetPayloadJson()` for dynamic payload access via `PostHogJson`
  - `ReloadFeatureFlagsAsync()` to manually refresh flags
  - `OnFeatureFlagsLoaded` event for flag update notifications
  - Person and group properties for flag targeting
- **Error Tracking**: Automatic capture of unhandled exceptions with stack traces
  - Manual exception capture via `CaptureException()`
  - Configurable debouncing to prevent exception spam
  - Unity-specific stack trace parsing
- **Application Lifecycle Events**: Automatic capture of install, update, open, and background events
- **Session Management**: Automatic session tracking
- **Opt-Out/Opt-In**: GDPR-compliant tracking controls
- **ScriptableObject Configuration**: Configure PostHog via Unity Inspector with `PostHogSettings` asset
  - Auto-initialization on app start
  - Test Connection button in editor
- **Storage**: File-based persistence (PlayerPrefs fallback for WebGL)
- **Async Operations**: Non-blocking file writes and network requests
- **Platform Support**: Windows, macOS, Linux, iOS, Android, WebGL (with limitations)
- **Performance**: Pre-allocated dictionaries, async file I/O, LRU cache for feature flags, batch event sending
