# Dialogue Reply Retry 1.1.1

First public release. Requires BepInEx 5 and Silverpine Modding Tools 1.13.1 or later on Silverpine 1.7.3. NovelAI Endpoint is optional.

- Retries a transient foreground model failure once with the original prompt; your line is not submitted to the game twice.
- Keeps a group conversation moving if speaker selection fails. A failed NPC reply can also be retried manually, and Ctrl+Backspace offers a way out of a stalled foreground model wait.
- Fixes the 1.1.0 custom NPC portrait regression by leaving both solo and group dialogue startup untouched.

Extract the ZIP into `BepInEx/plugins/`, or install just the standalone DLL. The SHA-256 file covers both downloads.
