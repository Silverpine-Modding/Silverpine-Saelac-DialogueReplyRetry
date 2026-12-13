# Dialogue Reply Retry 1.1.1

Recover from a dropped model request without retyping your line or restarting a group conversation. This standalone BepInEx 5 plugin is for Silverpine 1.7.3 and requires [Silverpine Modding Tools 1.13.1 or later](https://github.com/Silverpine-Modding/Silverpine-Saelac-Modding-Tools/releases). NovelAI is optional. No configuration needed.

1.1.1 fixes custom NPC portraits disappearing after the 1.1.0 update. The plugin now leaves both solo and group dialogue startup entirely to Silverpine. Recovery starts at reply generation or speaker selection; it does not wrap portrait loading or earlier scene preparation.

While waiting for NPC dialogue or a foreground utility request (including choosing the next group speaker), a recognized transport failure, HTTP 408, 429 or 5xx gets one automatic retry after one second. The retry uses the original model prompt, not the player-input callback: it does not repeat your line, restart the scene or re-invoke a trade. Successful replies are not rerolled. Invalid requests and authentication failures are not automatically retried. A server may already have processed a request lost in transit, so retrying can cost another generation.

- **Group speaker selection:** if the lookup still fails after your line, the plugin uses the current NPC if still present, or the first available group member. After an NPC's line it gives the turn to the player. If no NPC remains after player input, it offers Leave. It never generates a replacement for an already successful reply.
- **NPC reply:** if a reply cannot be obtained, the Modding Tools panel still offers **Retry this reply** (one further send per click) or **Stop retrying** (Silverpine's usual error/Leave flow).
- **Stalled dialogue:** during a pending foreground model call with the NPC spinner visible, **Ctrl+Backspace** abandons the wait and restores Silverpine's **Leave** control. A hint appears after 12 seconds. The shortcut is disabled during NPC action execution. A covered model call still pending after 90 seconds goes to its normal failure/fallback path; this local deadline does not automatically send a duplicate of a potentially live request. The provider's own timeout may fire sooner. The plugin can discard a late response, but cannot cancel work already performed by the provider.

The retry applies to model calls in the foreground dialogue chain, not to independent background work, rumor broadcasts or NPC action execution. It cannot restore an already lost chat or repair a previous running session. Prompts are held only in memory. If NovelAI is installed, failures also log UTC time, route type, Unity result, HTTP status, downloaded byte count, elapsed time including pacing, configured timeout and a coarse error category. Those diagnostics do not include URLs, keys, prompts, response bodies or NPC names.

## Install

With Silverpine closed, download the mod ZIP from [Releases](https://github.com/Silverpine-Modding/Silverpine-Saelac-DialogueReplyRetry/releases/latest) and extract it into `BepInEx/plugins/`. Alternatively, place the standalone DLL in `BepInEx/plugins/DialogueReplyRetry/`; use one installation method, not both. Launch the game normally. Look for “Dialogue Reply Retry 1.1.1 loaded” at startup. No changes to the base game, Modding Tools or endpoint DLLs are needed.

## Verification

Build from a checkout under `Silverpine/Plugin Development/`, or pass `-p:SilverpineGameDir="path/to/Silverpine"` to `dotnet build DialogueReplyRetry.csproj -c Release`. The game, BepInEx and Modding Tools assemblies are local build dependencies and are not redistributed.

Build `Tests/RetryChecks.csproj` with the same property for the integration checks. Run the resulting `RetryChecks.exe` in Silverpine's Mono runtime with the game directory as its argument. The checks use the installed NovelAI Endpoint DLL to verify optional diagnostics, but do not require a key or send model requests. They simulate transient failures, deadlines and speaker fallback, and verify that neither solo nor group portrait initialization is patched. They do not simulate a Unity canvas click.
