---
"com.posthog.unity": patch
---

Only clear cached feature flags when a `/flags` response's `quotaLimited` list contains `feature_flags`. The list names every resource whose quota is spent, so a response limited only on `recordings` used to wipe all flags.
