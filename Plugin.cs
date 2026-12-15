#nullable enable

using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Silverpine.ModdingTools;
using System;
using System.IO;
using UnityEngine;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("RumorChecks")]

namespace SilverpineMods.CustomRumors;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
[BepInDependency(
    Silverpine.ModdingTools.Plugin.PluginGuid,
    "1.9.3")]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid = "renegadex.silverpine.customrumors";
    public const string PluginName = "Custom Rumors";
    public const string PluginVersion = "1.6.6";

    internal static ManualLogSource Log { get; private set; } = null!;
    internal static ConfigFile Settings { get; private set; } = null!;

    internal static ConfigEntry<bool> CustomizationsEnabled { get; private set; }
        = null!;
    internal static ConfigEntry<bool> RumorGenerationEnabled { get; private set; }
        = null!;
    internal static ConfigEntry<int> MaximumRumorsPerNpcPerDay
        { get; private set; } = null!;
    internal static ConfigEntry<int> DailyLimitSemanticsVersion
        { get; private set; } = null!;
    internal static ConfigEntry<bool> AllowCrossFactionRumors { get; private set; }
        = null!;
    internal static ConfigEntry<int> RoutineAttemptChancePercent { get; private set; }
        = null!;
    internal static ConfigEntry<int> AvoidPlayerVisibilityChancePercent
        { get; private set; } = null!;
    internal static ConfigEntry<int> EarliestDeliveryHour { get; private set; }
        = null!;
    internal static ConfigEntry<int> LatestDeliveryHour { get; private set; }
        = null!;
    internal static ConfigEntry<bool> DarianIgnoresEarliestHour
        { get; private set; } = null!;
    internal static ConfigEntry<bool> PreferNearestRecipient { get; private set; }
        = null!;
    internal static ConfigEntry<bool> NpcRumorReactionsEnabled
        { get; private set; } = null!;

    private void Awake()
    {
        Log = Logger;
        Settings = Config;
        bool newConfiguration = !File.Exists(Config.ConfigFilePath);
        bool migrateLegacyUnlimited = ReadLegacyUnlimitedSetting();
        // BepInEx otherwise rewrites the entire file for each Bind and migration.
        BatchSettingsChanges(() =>
        {
            BindConfiguration();
            MigrateDailyLimitSemantics(migrateLegacyUnlimited);
            MigrateLegacyCrossFactionSetting(newConfiguration);
        });

        SerializationManager.OnFinishedLoadingSave += ResetWorld;
        DailyRumorCounts.RegisterPersistence();

        ModdingToolsMenu.RegisterSession(
            PluginGuid + ".main",
            "Custom Rumors",
            (_, session) => CustomRumorsWindow.Open(session),
            order: 330);
        InventoryModTools.RegisterSession(
            PluginGuid + ".game",
            "Custom Rumors",
            (_, session) => CustomRumorsWindow.Open(session),
            order: 330);

        Harmony.CreateAndPatchAll(typeof(Plugin).Assembly, PluginGuid);
        Log.LogInfo(
            "Custom Rumors initialized and registered its Modding Tools "
            + "unified interface and Tell Rumor player action.");
    }

    internal static void ResetWorld()
    {
        DailyRumorCounts.Reset();
        ReactionSession.Reset();
    }

    internal static void BatchSettingsChanges(Action edit)
    {
        bool autoSave = Settings.SaveOnConfigSet;
        Settings.SaveOnConfigSet = false;
        try
        {
            edit();
        }
        finally
        {
            Settings.SaveOnConfigSet = autoSave;
        }
        Settings.Save();
    }

    private void BindConfiguration()
    {
        CustomizationsEnabled = Config.Bind(
            "General",
            "Enabled",
            true,
            "Master switch for Custom Rumors. Disabled restores Silverpine's "
            + "vanilla rumor generation, targeting, scheduling, and recipient "
            + "selection behavior.");
        RumorGenerationEnabled = Config.Bind(
            "Generation",
            "Enabled",
            true,
            "Allow NPC conversations to generate new rumors. Existing queued "
            + "rumors can still be delivered when this is disabled.");
        MaximumRumorsPerNpcPerDay = Config.Bind(
            "Generation",
            "MaximumRumorsPerNpcPerDay",
            1,
            new ConfigDescription(
                "Maximum new rumors each NPC may choose per in-game day. "
                + "Use -1 for unlimited, 0 to disable new rumors, or 1 for "
                + "Silverpine's vanilla limit.",
                new AcceptableValueRange<int>(-1, 100)));
        DailyLimitSemanticsVersion = Config.Bind(
            "Migration",
            "DailyLimitSemanticsVersion",
            0,
            "Internal migration marker for daily rumor-limit values. Do not "
            + "edit this setting.");
        AllowCrossFactionRumors = Config.Bind(
            "Generation",
            "AllowCrossFactionRumors",
            false,
            "Allow newly generated rumors to retain recipients from another "
            + "faction. Disabled preserves Silverpine's same-faction rule.");
        RoutineAttemptChancePercent = Config.Bind(
            "Delivery",
            "RoutineAttemptChancePercent",
            10,
            new ConfigDescription(
                "Chance that an eligible NPC tries to schedule a queued rumor "
                + "when Silverpine evaluates its multi-rumor routine. Vanilla "
                + "is 10 percent.",
                new AcceptableValueRange<int>(0, 100)));
        AvoidPlayerVisibilityChancePercent = Config.Bind(
            "Delivery",
            "AvoidPlayerVisibilityChancePercent",
            95,
            new ConfigDescription(
                "Chance to postpone a rumor attempt when the source NPC can "
                + "see the player. Vanilla is 95 percent.",
                new AcceptableValueRange<int>(0, 100)));
        EarliestDeliveryHour = Config.Bind(
            "Delivery",
            "EarliestHour",
            8,
            new ConfigDescription(
                "First inclusive hour when normal rumor delivery can begin. "
                + "Set later than LatestHour for an overnight window.",
                new AcceptableValueRange<int>(0, 23)));
        LatestDeliveryHour = Config.Bind(
            "Delivery",
            "LatestHour",
            22,
            new ConfigDescription(
                "Last inclusive hour when rumor delivery can begin. Set "
                + "earlier than EarliestHour for an overnight window.",
                new AcceptableValueRange<int>(0, 23)));
        DarianIgnoresEarliestHour = Config.Bind(
            "Delivery",
            "DarianIgnoresEarliestHour",
            true,
            "Let Darian receive rumors before EarliestHour when the configured hours "
            + "do not form an overnight window. This is vanilla behavior.");
        PreferNearestRecipient = Config.Bind(
            "Delivery",
            "PreferNearestRecipient",
            true,
            "Choose the closest currently eligible rumor recipient. Disabled "
            + "chooses randomly from the eligible recipients.");
        NpcRumorReactionsEnabled = Config.Bind(
            "Reactions",
            "NpcToNpcReactionsEnabled",
            false,
            "Generate one private, in-character feeling when an NPC receives "
            + "a rumor from another NPC. The reaction is stored in both NPCs' "
            + "rumor memories and written to the BepInEx log, but is never "
            + "shown to the player.");
    }

    private static void MigrateLegacyCrossFactionSetting(
        bool newConfiguration)
    {
        if (!newConfiguration
            || !TryReadLegacyCrossFactionSetting(out bool legacyValue))
        {
            return;
        }

        AllowCrossFactionRumors.Value = legacyValue;
        Log.LogInfo(
            "Migrated Rumors.AllowCrossFactionRumors=" + legacyValue
            + " from Dynamic NPC Relationships.");
    }

    internal static bool ReadLegacyUnlimitedSetting()
    {
        string configPath = Settings.ConfigFilePath;
        if (!File.Exists(configPath))
            return false;

        try
        {
            string section = "";
            bool hasNewSetting = false;
            bool legacyValue = false;
            bool version12 = false;
            bool zeroLimit = false;
            foreach (string rawLine in File.ReadLines(configPath))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("## Settings file was created by plugin Custom Rumors v1.2.",
                    StringComparison.OrdinalIgnoreCase))
                    version12 = true;
                if (line.StartsWith("[", StringComparison.Ordinal)
                    && line.EndsWith("]", StringComparison.Ordinal))
                {
                    section = line.Substring(1, line.Length - 2).Trim();
                    continue;
                }

                int separator = line.IndexOf('=');
                if (!section.Equals(
                        "Generation", StringComparison.OrdinalIgnoreCase)
                    || separator < 0)
                {
                    continue;
                }

                string key = line.Substring(0, separator).Trim();
                string rawValue = line.Substring(separator + 1).Trim();
                if (key.Equals(
                    "MaximumRumorsPerNpcPerDay",
                    StringComparison.OrdinalIgnoreCase))
                {
                    hasNewSetting = true;
                    zeroLimit = int.TryParse(rawValue, out int limit) && limit == 0;
                }
                else if (key.Equals(
                        "AllowMultipleRumorsPerNpcPerDay",
                        StringComparison.OrdinalIgnoreCase)
                    && bool.TryParse(rawValue, out bool parsed))
                {
                    legacyValue = parsed;
                }
            }

            return hasNewSetting ? version12 && zeroLimit : legacyValue;
        }
        catch (Exception exception)
        {
            Log.LogWarning(
                "Could not inspect the former multiple-rumor setting: "
                + exception.Message);
            return false;
        }
    }

    internal static void MigrateDailyLimitSemantics(
        bool legacyUnlimited)
    {
        const int currentSemanticsVersion = 2;
        if (DailyLimitSemanticsVersion.Value >= currentSemanticsVersion)
            return;

        // Version 1.2 used zero for unlimited. Version 1.1 used an enabled
        // boolean for the same behavior. Preserve both meanings once, before
        // zero becomes the explicit disabled value.
        if (legacyUnlimited || (DailyLimitSemanticsVersion.Value == 1
            && MaximumRumorsPerNpcPerDay.Value == 0))
            MaximumRumorsPerNpcPerDay.Value = -1;
        DailyLimitSemanticsVersion.Value = currentSemanticsVersion;
        Log.LogInfo(
            "Updated daily rumor-limit semantics: -1 is unlimited and 0 is "
            + "disabled.");
    }

    private static bool TryReadLegacyCrossFactionSetting(out bool value)
    {
        value = false;
        string legacyPath = Path.Combine(
            Paths.ConfigPath,
            "renegadex.silverpine.dynamicnpcrelationships.cfg");
        if (!File.Exists(legacyPath))
            return false;

        try
        {
            string section = "";
            foreach (string rawLine in File.ReadLines(legacyPath))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("[", StringComparison.Ordinal)
                    && line.EndsWith("]", StringComparison.Ordinal))
                {
                    section = line.Substring(1, line.Length - 2).Trim();
                    continue;
                }

                int separator = line.IndexOf('=');
                if (!section.Equals("Rumors", StringComparison.OrdinalIgnoreCase)
                    || separator < 0
                    || !line.Substring(0, separator).Trim().Equals(
                        "AllowCrossFactionRumors",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return bool.TryParse(
                    line.Substring(separator + 1).Trim(),
                    out value);
            }
        }
        catch (Exception exception)
        {
            Log.LogWarning(
                "Could not migrate the legacy cross-faction rumor setting: "
                + exception.Message);
        }

        return false;
    }

    public static bool IsCrossFactionRumorBypassEnabled() =>
        CustomizationsEnabled?.Value == true
        && AllowCrossFactionRumors?.Value == true;

    public static bool SetCrossFactionRumorBypassEnabled(bool enabled)
    {
        if (AllowCrossFactionRumors == null || Settings == null)
            return false;
        if (AllowCrossFactionRumors.Value == enabled)
            return true;

        AllowCrossFactionRumors.Value = enabled;
        if (!Settings.SaveOnConfigSet)
            Settings.Save();
        Log.LogInfo(
            "Cross-faction rumor targeting "
            + (enabled ? "enabled." : "disabled."));
        return true;
    }

    internal static bool AreRumorFactionsCompatible(
        Faction targetFaction,
        Faction sourceFaction) =>
        targetFaction == sourceFaction
        || IsCrossFactionRumorBypassEnabled();

    internal static bool RollPercent(int percentage)
    {
        int clamped = Mathf.Clamp(percentage, 0, 100);
        return clamped >= 100
            || (clamped > 0 && UnityEngine.Random.value * 100f < clamped);
    }

    internal static bool IsDeliveryHourAllowed(
        NPCName target,
        int hour)
    {
        return IsDeliveryHourAllowed(target, hour, EarliestDeliveryHour.Value,
            LatestDeliveryHour.Value, DarianIgnoresEarliestHour.Value);
    }

    internal static bool IsDeliveryHourAllowed(
        NPCName target, int hour, int earliest, int latest, bool darianException)
    {
        bool overnight = earliest > latest;
        bool inWindow = overnight
            ? hour >= earliest || hour <= latest
            : hour >= earliest && hour <= latest;
        if (inWindow)
            return true;

        return !overnight
            && target == NPCName.Darian
            && darianException
            && hour < earliest;
    }

    private void OnDestroy()
    {
        // Silverpine destroys the bootstrap host while gameplay continues.
        // Persistent patches, configuration, and Modding Tools registrations
        // intentionally remain alive for the lifetime of the process.
        Log.LogInfo(
            "Plugin host destroyed during Silverpine bootstrap; persistent "
            + "rumor patches and Modding Tools registrations remain installed.");
    }
}
