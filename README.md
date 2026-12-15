# Custom Rumors

Custom Rumors is a BepInEx 5 plugin for Silverpine 1.7.3 that makes the NPC
rumor system configurable. It owns the cross-faction rumor override formerly
included in Dynamic NPC Relationships.

**Current version:** 1.6.6

## Features

- Enable or disable new rumor generation without deleting queued rumors.
- Set a per-NPC daily cap for newly chosen rumors. Use `-1` for unlimited or
  `0` to disable new rumors. NPCs can still deliver previously queued rumors.
- Allow newly generated rumors to target NPCs in other factions.
- Configure the chance that an NPC schedules a rumor-delivery routine.
- Configure how strongly NPCs avoid delivering rumors while they can see the
  player.
- Configure inclusive delivery hours, including overnight windows.
- Allow or prevent early deliveries to Darian.
- Choose the nearest eligible recipient, as in vanilla, or a random eligible
  recipient.
- Optionally let receiving NPCs privately react to NPC-delivered rumors. Their
  reaction goes to both NPCs' memories and the BepInEx log. The player
  receives no notification about the reaction.
- Open the single **Custom Rumors** Modding Tools entry and switch between its
  **Settings** and **Rumor Composer** tabs.
- Select a loaded sender and recipient from searchable dropdowns, type the
  rumor yourself, then either add it to the normal rumor queue or force its
  delivery immediately.
- Use **Tell Rumor** from the inventory Actions menu or the player-action radial
  wheel, select a nearby NPC, and type a rumor without opening dialogue. The
  NPC gives one short in-character response expressing how they feel, and both
  the rumor and that feeling are saved to the NPC's rumor memory. **Tell
  Rumor** appears after Silverpine's built-in actions in both menus.

Turning off `General.Enabled` restores vanilla generation and scheduling,
hides **Tell Rumor** and prevents new manual deliveries. An existing forced
delivery can finish. Settings apply immediately. BepInEx saves them in
`BepInEx/config/renegadex.silverpine.customrumors.cfg`.

Cross-faction targeting affects only rumors generated after the setting is
enabled. It does not rewrite recipient lists already stored in a save. Acacia
uses the same faction rule as the other NPCs.

Silverpine limits how often an NPC can choose a rumor after a conversation.
`Generation.MaximumRumorsPerNpcPerDay` defaults to `1`. Values from `1` through
`100` set a daily cap, `-1` allows unlimited choices and `0` disables new
choices. Only successful automatic choices count. Counts reset at the start of
each in-game day.

Modding Tools 1.10.0 and later store exact daily counts in each save's
`.moddingtools` companion file. Keep this file with its matching save when
copying or restoring a game. Without a matching counter, including on Modding
Tools 1.9.3, Custom Rumors uses the game's daily flag and surviving decision
memories. Silverpine keeps only 25 recent happenings per NPC, so older choices
may be missing from the reconstructed count.

The scheduler uses the first queued rumor with an eligible recipient. Empty
entries are removed. Sleeping, following or temporarily absent recipients
stay queued while other deliveries proceed. The overnight window includes
both endpoints. Darian's early exception applies only to daytime schedules.

Forced rumors use Silverpine's own serializable pass-on-rumor routine. The
selected sender travels to the selected recipient, performs the normal visible
telling/listening activities, and writes the normal rumor memory to both NPCs.
The stable forced-routine marker survives saving and loading while a delivery
is in progress. Queue mode instead creates a normal saved rumor for the chosen
sender and recipient and lets the configured scheduler deliver it. Both are
manual actions and do not count against
`Generation.MaximumRumorsPerNpcPerDay`.

`Reactions.NpcToNpcReactionsEnabled` defaults to `false`. When enabled, each
successful NPC-to-NPC delivery asks the receiving NPC for one short,
in-character feeling about the rumor and adds that reaction to both the
recipient's and sender's rumor memories. The generated response also goes to the BepInEx log.
A recipient handles one reaction at a time. Further private reactions wait
in order while that NPC is responding to the player or another NPC. Pending
responses are discarded when loading a save. NPC-to-NPC reactions never
display a notification or floating text to the player. Reaction generation
uses a private two-NPC context that excludes the player and bystanders.
Narrated or observer-aware output is stripped or rejected and retried instead
of being written unfiltered to memory. Reactions may contain multiple
sentences and do not need first-person pronouns such as "I", "me", or "my".
Natural direct replies such as "Thank you for the warning, Brier." are valid.
For both player and NPC deliveries, reaction memories keep only the first
spoken line after leading blank lines. Later lines such as "Emotion: worried"
stay out of memory. Multiple sentences on the retained line are allowed.
Private NPC replies use Silverpine's normal model-dependent conversation
word cap. The full normalized private response remains in the diagnostic log.

## Migration from Dynamic NPC Relationships

Dynamic NPC Relationships 1.19.0 no longer patches rumor generation and no
longer owns `Rumors.AllowCrossFactionRumors`. On its first run, Custom Rumors
copies that legacy value from Dynamic NPC Relationships' CFG when the new
Custom Rumors CFG does not yet exist.

Update Dynamic NPC Relationships to 1.19.0 or later when installing this
plugin. Version 1.18.0 still contains the old cross-faction transpiler and must
not be used alongside Custom Rumors.

Dynamic NPC Relationships remains optional. When it is installed, successful
rumor deliveries can still award its configured `RumorExchangeGain`; it no
longer controls how rumors are generated or scheduled.

## Installation

1. Install BepInEx 5 and Modding Tools Menu 1.9.3 or later.
2. Place `CustomRumors.dll` in `BepInEx/plugins/CustomRumors/`.
3. If Dynamic NPC Relationships is installed, update it to 1.19.0 or later.
4. Start Silverpine and open **Custom Rumors** from Modding Tools.

Only one shared copy of `ModdingTools.dll` should be installed.

## Lifecycle

The plugin installs its Harmony patches and registers its unified tool
synchronously in BepInEx `Awake`. Silverpine destroys the initial BepInEx host
during its main-menu-to-game bootstrap, so the plugin deliberately does not
unpatch Harmony or unregister persistent callbacks from `OnDestroy`. The
temporary unified window is a `ModToolBehaviour` and releases its session
normally when it closes or is destroyed. The **Tell Rumor** ability uses
Silverpine's native action-menu, targeting, and text-input lifecycles.

## Build

Use Modding Tools 1.10.0 or later for the build references. The resulting
plugin also runs with 1.9.3. Run from the game directory.

```powershell
dotnet build "Plugin Development/CustomRumors/CustomRumors.csproj" --configuration Release
```

## Regression checks

With the game, BepInEx and the sibling Modding Tools source tree installed,
run these commands from the game directory. The test runner uses Silverpine's
Mono runtime and a separate test directory. It stubs Unity scene access and
model replies. It never opens a player save or changes the live config.

```powershell
dotnet build "Plugin Development/CustomRumors/CustomRumors.csproj" -c Release -p:ModdingToolsProject=UseInstalledDll
dotnet build "Plugin Development/CustomRumors/Tests/RumorChecks.csproj" -c Release
dotnet build "Plugin Development/ModdingTools/Tests/RacialTraits/MonoRuntime/Host/Host.csproj" -c Release
dotnet "Plugin Development/ModdingTools/Tests/RacialTraits/MonoRuntime/Host/bin/Release/net9.0/Host.dll" . "Plugin Development/CustomRumors/Tests/bin/Release/net48/RumorChecks.exe"
```

The headless host can print Unity internal-call diagnostics for missing
engine functions. Check the exit code and final assertion count. Verify
rendering, targeting, pathfinding and live model behavior in Silverpine.
