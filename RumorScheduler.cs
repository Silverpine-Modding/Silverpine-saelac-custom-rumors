#nullable enable

using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;

namespace SilverpineMods.CustomRumors;

[HarmonyPatch(typeof(DynamicRoutineStarter_MultiRumor),
    nameof(DynamicRoutineStarter_MultiRumor.GetOverrideRoutine))]
internal static class ConfigurableRumorRoutinePatch
{
    // GetRumor only exposes index zero. A stale first item must not prevent
    // other deliveries or cause temporarily unloaded targets to be deleted.
    private static readonly AccessTools.FieldRef<RumorManager, Dictionary<NPCName, List<Rumor>>> Queues =
        AccessTools.FieldRefAccess<RumorManager, Dictionary<NPCName, List<Rumor>>>("rumors");

    [HarmonyPrefix]
    private static bool BuildConfiguredRoutine(
        DynamicRoutineStarter_MultiRumor __instance, ref NPCRoutine __result)
    {
        if (!Plugin.CustomizationsEnabled.Value)
            return true;
        __result = GetConfiguredRoutine(__instance.owner)!;
        return false;
    }

    internal static void EnsureBucket(RumorManager manager, NPCName name)
    {
        // A save made with fewer custom NPC slots may lack this sender.
        var queues = Queues(manager);
        if (!queues.TryGetValue(name, out var list) || list == null)
            queues[name] = new List<Rumor>();
    }

    private static NPCRoutine? GetConfiguredRoutine(NPCRoutineExecutor owner)
    {
        if (owner == null || owner.neuralNPC == null || owner.neuralNPC.sleeping
            || RumorManager.Instance == null || WorldInfoManager.Instance == null)
            return null;

        NPCName sender = owner.neuralNPC.npcName;
        if (!Queues(RumorManager.Instance).TryGetValue(sender, out var queue)
            || queue == null || queue.Count == 0
            || !Plugin.RollPercent(Plugin.RoutineAttemptChancePercent.Value))
            return null;

        int hour = WorldInfoManager.Instance.GetCurrentHourOfDay();
        bool allowAll = Plugin.IsDeliveryHourAllowed(NPCName.None, hour);
        if (!allowAll && !Plugin.IsDeliveryHourAllowed(NPCName.Darian, hour))
            return null;

        int avoidance = Plugin.AvoidPlayerVisibilityChancePercent.Value;
        if (avoidance > 0 && TurfCollider.CanSeePlayer(owner.transform)
            && Plugin.RollPercent(avoidance))
            return null;

        bool nearest = Plugin.PreferNearestRecipient.Value;
        return SelectRoutine(owner, queue, allowAll, nearest,
            nearest ? owner.transform.GetVector2IntPosition() : default);
    }

    private static NeuralNPC? GetEligibleRecipient(NPCRoutineExecutor owner, NPCName name,
        out Vector2Int position)
    {
        position = default;
        if (!NeuralNPC.neuralNPCs.TryGetValue(name, out var npc) || npc == null
            || npc.npcName != name || npc.sleeping || !npc.isActiveAndEnabled
            || !npc.TryGetComponent(out NPCRoutineExecutor executor)
            || executor.currentRoutine == null || executor.pathfindingEntity == null
            || !owner.IsCloseForMeeting(npc) || IsFollowing(executor))
            return null;
        position = npc.transform.GetVector2IntPosition();
        return npc;
    }

    internal static NPCRoutine? SelectRoutine(NPCRoutineExecutor owner, List<Rumor> queue,
        bool allowAll, bool nearest, Vector2Int origin)
    {
        NPCName sender = owner.neuralNPC.npcName;
        // NPCName slots 1-18 fit in a single mask. Cache only for this scan:
        // a large queue may reference the same unavailable NPC many times.
        ulong unavailable = 0;
        for (int i = 0; i < queue.Count; ++i)
        {
            Rumor rumor = queue[i];
            if (IsInvalid(rumor, sender))
            {
                queue.RemoveAt(i--);
                continue;
            }

            NeuralNPC? recipient = null;
            Vector2Int destination = default;
            int eligible = 0;
            int bestDistance = int.MaxValue;
            ulong seen = 0;
            foreach (NPCName name in rumor.targetNPCNames)
            {
                if (name == sender || name == NPCName.None || (!allowAll && name != NPCName.Darian))
                    continue;
                ulong bit = (uint)name < 64 ? 1UL << (int)name : 0;
                if (((unavailable | seen) & bit) != 0)
                    continue;
                seen |= bit;
                var npc = GetEligibleRecipient(owner, name, out var position);
                if (npc == null)
                {
                    unavailable |= bit;
                    continue;
                }

                if (nearest)
                {
                    int distance = (position - origin).sqrMagnitude;
                    if (distance >= bestDistance)
                        continue;
                    bestDistance = distance;
                }
                else if (++eligible > 1 && UnityEngine.Random.Range(0, eligible) != 0)
                {
                    // Reservoir sampling gives every eligible target equal odds.
                    continue;
                }
                recipient = npc;
                destination = position;
            }

            if (recipient == null)
                continue;
            NPCName target = recipient.npcName;
            string displayName = recipient.GetFinalName();
            var routine = new NPCRoutine(
                $"going to {displayName} to tell {recipient.Pronouns.Him()}: {rumor.toTell}",
                $"telling {displayName}: {rumor.toTell}",
                $"on {owner.neuralNPC.Pronouns.His()} way to {displayName}",
                destination,
                new RoutineArgument_PassOnRumor(target, rumor.toTell));
            ConsumeTarget(queue, i, sender, target);
            return routine;
        }
        return null;
    }

    internal static bool IsInvalid(Rumor? rumor, NPCName sender)
    {
        if (rumor?.targetNPCNames == null || string.IsNullOrWhiteSpace(rumor.toTell))
            return true;
        foreach (var name in rumor.targetNPCNames)
            if (name != NPCName.None && name != sender)
                return false;
        return true;
    }

    internal static void ConsumeTarget(List<Rumor> queue, int index, NPCName sender, NPCName target)
    {
        var names = queue[index].targetNPCNames;
        for (int i = names.Count - 1; i >= 0; --i)
            if (names[i] == target || names[i] == sender || names[i] == NPCName.None)
                names.RemoveAt(i);
        if (names.Count == 0)
            queue.RemoveAt(index);
    }

    // Match the game's current + suspended routine check without allocating
    // a combined List and LINQ iterator for each candidate.
    internal static bool IsFollowing(NPCRoutineExecutor executor)
    {
        static bool Follows(NPCRoutine routine) =>
            routine?.GetRoutineArgument<IFollowingPlayerNPCRoutineArgument>()?.IsFollowingPlayer() == true;
        if (Follows(executor.currentRoutine))
            return true;
        foreach (var routine in executor.preOverrideRoutines)
            if (Follows(routine))
                return true;
        return false;
    }
}
