#nullable enable

using HarmonyLib;
using Silverpine.ModdingTools;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace SilverpineMods.CustomRumors;

internal static class DailyRumorCounts
{
    private sealed class Counter
    {
        internal int Day = -1;
        internal int Count;
    }

    private static ConditionalWeakTable<NeuralNPC, Counter> counters = new();
    private static readonly FieldInfo? Memories =
        AccessTools.Field(typeof(NeuralNPC), "thingsThatHappened");
    private static readonly FieldInfo GeneratedToday =
        AccessTools.Field(typeof(NeuralNPC), "generatedARumorToday");

    internal static void Reset() => counters = new();

    internal static bool AtLimit(NeuralNPC npc, bool generatedToday)
    {
        if (!Plugin.CustomizationsEnabled.Value)
            return generatedToday;

        int maximum = Plugin.MaximumRumorsPerNpcPerDay.Value;
        if (maximum <= 0)
            return maximum == 0;
        if (maximum == 1)
            return generatedToday;

        return WorldInfoManager.Instance != null
            && GetCounter(npc, WorldInfoManager.Instance.GetCurrentDay(), generatedToday).Count >= maximum;
    }

    // Generation can yield twice. A different request may have filled the
    // last slot, or the user may have disabled generation while we waited.
    internal static bool CanCommit(NeuralNPC npc)
    {
        if (!ReactionSession.IsCurrent(npc) || RumorManager.Instance == null)
            return false;
        if (!Plugin.CustomizationsEnabled.Value)
            return true;
        if (!Plugin.RumorGenerationEnabled.Value)
            return false;
        bool generatedToday = (bool)GeneratedToday.GetValue(npc);
        // Seed legacy saves before the new memory can evict an old decision,
        // even if the user switches from unlimited to a finite cap later.
        if (Plugin.MaximumRumorsPerNpcPerDay.Value < 0)
        {
            GetCounter(npc, WorldInfoManager.Instance.GetCurrentDay(), generatedToday);
            return true;
        }
        return !AtLimit(npc, generatedToday);
    }

    // Called only after the native generation path actually queues a rumor.
    // The native decision memory already includes the new entry at this point.
    internal static void Record(NeuralNPC npc)
    {
        if (WorldInfoManager.Instance == null)
            return;
        int day = WorldInfoManager.Instance.GetCurrentDay();
        if (counters.TryGetValue(npc, out Counter state) && state.Day == day)
            state.Count++;
        else
            GetCounter(npc, day, true);
    }

    private static Counter GetCounter(NeuralNPC npc, int day, bool generatedToday)
    {
        Counter state = counters.GetValue(npc, _ => new Counter());
        if (state.Day != day)
        {
            state.Day = day;
            state.Count = 0;
            if (generatedToday && Memories?.GetValue(npc)
                is List<NeuralNPC.AdvancedMemoryElement> memories)
            {
                state.Count = CountDecisions(memories, day, npc.GetFinalName());
            }
        }
        if (generatedToday && state.Count == 0)
            state.Count = 1;
        return state;
    }

    internal static int CountDecisions(
        List<NeuralNPC.AdvancedMemoryElement> memories, int day, string name)
    {
        int count = 0;
        string prefix = name + " decided to later tell ";
        foreach (var memory in memories)
        {
            if (memory != null && memory.turnCount >= 0
                && memory.turnCount / WorldInfoManager.DAY_TURN_LENGTH == day
                && memory.memoryType == NeuralNPC.AdvancedMemoryElement.MemoryType.Default
                && memory.memory?.StartsWith(prefix, StringComparison.Ordinal) == true)
            {
                count++;
            }
        }
        return count;
    }

    // The companion API was introduced in Modding Tools 1.10. Keep 1.9.3
    // usable by resolving this method only if the API is available.
    internal static void RegisterPersistence()
    {
        if (typeof(ModdingToolsMenu).Assembly.GetType("Silverpine.ModdingTools.ModSaveData") == null)
            return;
        try
        {
            RegisterCompanion();
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning("Could not register daily counts. Using saved NPC memories. " + ex.Message);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterCompanion()
    {
        ModSaveData.Register(Plugin.PluginGuid, new ModSaveDataDefinition
        {
            Id = Plugin.PluginGuid + ".daily-counts",
            Capture = Capture,
            Restore = Restore,
            Reset = Plugin.ResetWorld
        });
    }

    private static string Capture()
    {
        if (WorldInfoManager.Instance == null)
            return "";
        int day = WorldInfoManager.Instance.GetCurrentDay();
        var data = new StringBuilder(day.ToString(CultureInfo.InvariantCulture));
        foreach (var pair in NeuralNPC.neuralNPCs)
        {
            NeuralNPC npc = pair.Value;
            if (npc == null || !counters.TryGetValue(npc, out Counter state)
                || state.Day != day || state.Count <= 0)
                continue;
            // The slot alone is not a stable identifier for a custom NPC.
            data.Append('\n').Append(((int)pair.Key).ToString(CultureInfo.InvariantCulture))
                .Append(' ').Append(state.Count.ToString(CultureInfo.InvariantCulture))
                .Append(' ').Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(npc.GetFinalName())));
        }
        return data.ToString();
    }

    private static void Restore(string data)
    {
        if (string.IsNullOrEmpty(data) || WorldInfoManager.Instance == null)
            return;
        var restored = new ConditionalWeakTable<NeuralNPC, Counter>();
        using var reader = new StringReader(data);
        int day = int.Parse(reader.ReadLine()!, CultureInfo.InvariantCulture);
        if (day != WorldInfoManager.Instance.GetCurrentDay())
            return;
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string[] fields = line.Split(' ');
            if (fields.Length != 3)
                throw new InvalidDataException("Invalid daily rumor counter.");
            NPCName slot = (NPCName)int.Parse(fields[0], CultureInfo.InvariantCulture);
            int count = int.Parse(fields[1], CultureInfo.InvariantCulture);
            string name = Encoding.UTF8.GetString(Convert.FromBase64String(fields[2]));
            if (count <= 0 || count == int.MaxValue)
                throw new InvalidDataException("Invalid daily rumor count.");
            if (NeuralNPC.neuralNPCs.TryGetValue(slot, out var npc)
                && npc != null && npc.GetFinalName() == name)
                restored.Add(npc, new Counter { Day = day, Count = count });
        }
        counters = restored;
    }
}
