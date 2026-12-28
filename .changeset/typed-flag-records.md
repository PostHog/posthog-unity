---
'com.posthog.unity': minor
---

Request `/flags/?v=4` and read its typed flag records. Feature flag getters and events are unchanged.

Numbers in events are written with full precision, `GetPayloadJson()` reads decimal numbers the same in every culture, and escaped characters in JSON from the server are decoded.
