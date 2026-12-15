#nullable enable

using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace SilverpineMods.CustomRumors;

internal static class ForcedRumorDelivery
{
    internal const int MaximumTextLength = 1000;
    internal const string RoutineId =
        Plugin.PluginGuid + ".forced-rumor-delivery";
    // Silverpine leaves currentActiveDialogNeuralNPC set after closing the box.
    internal static bool InConversation(NeuralNPC npc) =>
        DialogBox.Instance != null && DialogBox.Instance.isOpen
        && (ReferenceEquals(NeuralNPC.currentActiveDialogNeuralNPC, npc)
            || NeuralNPC.multiDialogParticipants?.Contains(npc) == true);

    private static bool TryPrepare(
        NPCName sourceName, NPCName targetName, string text,
        out NeuralNPC source, out NeuralNPC target, out string normalizedText, out string status)
    {
        source = target = null!;
        normalizedText = NormalizeText(text);
        if (!Plugin.CustomizationsEnabled.Value)
            status = "Enable Customizations before creating a rumor.";
        else if (normalizedText.Length == 0)
            status = "Type a rumor first.";
        else if (normalizedText.Length > MaximumTextLength)
            status = "Rumors can contain at most " + MaximumTextLength + " characters.";
        else if (sourceName == NPCName.None || targetName == NPCName.None)
            status = "Select both a sender and a recipient.";
        else if (sourceName == targetName)
            status = "The sender and recipient must be different NPCs.";
        else if (Player.Instance == null || RumorManager.Instance == null || SerializationManager.loadingSave)
            status = "Load a game before creating a rumor.";
        else if (!NeuralNPC.neuralNPCs.TryGetValue(sourceName, out source) || source == null || source.npcName != sourceName)
            status = "The selected sender is not currently loaded.";
        else if (!NeuralNPC.neuralNPCs.TryGetValue(targetName, out target) || target == null || target.npcName != targetName)
            status = "The selected recipient is not currently loaded.";
        else
        {
            status = "";
            return true;
        }
        return false;
    }

    internal static bool TryQueue(
        NPCName sourceName,
        NPCName targetName,
        string rumorText,
        out string status)
    {
        if (!TryPrepare(sourceName, targetName, rumorText, out var source, out var target,
                out string normalizedText, out status))
            return false;

        var rumor = new Rumor(
            normalizedText,
            new List<NPCName> { targetName });
        try
        {
            ConfigurableRumorRoutinePatch.EnsureBucket(RumorManager.Instance, sourceName);
            RumorManager.Instance.AddRumor(sourceName, rumor);
        }
        catch (Exception exception)
        {
            Plugin.Log.LogError(
                "Could not queue a manual rumor from "
                + source.GetFinalName() + " to " + target.GetFinalName()
                + ": " + exception);
            status = "The rumor could not be queued; see the BepInEx log.";
            return false;
        }

        Plugin.Log.LogInfo(
            "Queued manual rumor from " + source.GetFinalName()
            + " to " + target.GetFinalName() + ": \""
            + normalizedText + "\"");
        status = "Queued " + source.GetFinalName() + " to tell "
            + target.GetFinalName() + " the typed rumor.";
        return true;
    }

    internal static bool TryStart(
        NPCName sourceName,
        NPCName targetName,
        string rumorText,
        out string status)
    {
        if (!TryPrepare(sourceName, targetName, rumorText, out var source, out var target,
                out string normalizedText, out status))
            return false;
        if (InConversation(source) || InConversation(target))
        {
            status = "Finish the active conversation involving the sender or "
                + "recipient first.";
            return false;
        }

        NPCRoutineExecutor sourceExecutor =
            source.GetComponent<NPCRoutineExecutor>();
        NPCRoutineExecutor targetExecutor =
            target.GetComponent<NPCRoutineExecutor>();
        if (!Ready(sourceExecutor) || !sourceExecutor.TryGetComponent(out EntityMover _))
        {
            status = source.GetFinalName()
                + " is not ready to start a delivery routine.";
            return false;
        }
        if (!Ready(targetExecutor) || !targetExecutor.TryGetComponent(out EntityMover _))
        {
            status = target.GetFinalName()
                + " is not ready to receive a rumor.";
            return false;
        }
        if (HasForcedRoutine(sourceExecutor))
        {
            status = source.GetFinalName()
                + " is already carrying a forced rumor.";
            return false;
        }

        string sourceDisplayName = source.GetFinalName();
        string targetDisplayName = target.GetFinalName();
        try
        {
            var argument = new RoutineArgument_PassOnRumor(
                targetName,
                normalizedText);
            var routine = new NPCRoutine(
                "going to " + targetDisplayName + " to tell "
                    + target.Pronouns.Him() + ": " + normalizedText,
                "telling " + targetDisplayName + ": " + normalizedText,
                "on " + source.Pronouns.His() + " way to "
                    + targetDisplayName,
                target.transform.GetVector2IntPosition(),
                argument)
            {
                id = RoutineId
            };
            StartDelivery(sourceExecutor, routine);
        }
        catch (Exception exception)
        {
            Plugin.Log.LogError(
                "Could not start a forced rumor from " + sourceDisplayName
                + " to " + targetDisplayName + ": " + exception);
            status = "The forced rumor could not start; see the BepInEx log.";
            return false;
        }

        Plugin.Log.LogInfo(
            "Started forced rumor delivery from " + sourceDisplayName
            + " to " + targetDisplayName + ": \"" + normalizedText + "\"");
        status = "Sent " + sourceDisplayName + " to tell "
            + targetDisplayName + " the typed rumor.";
        return true;
    }

    internal static string NormalizeText(string text) =>
        (text ?? "")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

    private static bool Ready(NPCRoutineExecutor executor) =>
        executor != null && executor.isActiveAndEnabled && executor.currentRoutine != null
        && executor.pathfindingEntity != null;

    private static bool HasForcedRoutine(NPCRoutineExecutor executor)
    {
        if (IsForcedRoutine(executor.currentRoutine))
            return true;
        foreach (var suspended in executor.preOverrideRoutines)
            if (IsForcedRoutine(suspended))
                return true;
        return false;
    }

    internal static void StartDelivery(NPCRoutineExecutor executor, NPCRoutine routine)
    {
        // StartOverrideRoutine pushes the current routine before running OnUnset.
        // Undo just that push if starting fails. An adjacent delivery can also
        // complete synchronously inside OnSet, legitimately replacing the routine.
        var previous = executor.currentRoutine;
        var stack = executor.preOverrideRoutines;
        var oldTop = stack.First;
        try
        {
            executor.StartOverrideRoutine(routine);
            if (ReferenceEquals(executor.currentRoutine, previous))
                throw new InvalidOperationException("The delivery routine did not start.");
        }
        catch
        {
            if (ReferenceEquals(executor.currentRoutine, previous)
                && stack.First?.Value == previous && stack.First.Next == oldTop)
                stack.RemoveFirst();
            else
                StopRoutine(routine);
            throw;
        }
    }

    internal static bool IsForcedRoutine(NPCRoutine? routine) =>
        routine != null
        && string.Equals(routine.id, RoutineId, StringComparison.Ordinal);

    internal static void StopMissingTargetRoutine(NPCRoutine routine)
    {
        Plugin.Log.LogWarning(
            "Stopped a forced rumor because its selected recipient is no "
            + "longer loaded.");
        StopRoutine(routine);
    }

    internal static void Complete(
        NPCRoutine routine,
        NeuralNPC target,
        string rumorText)
    {
        NPCRoutineExecutor sourceExecutor = routine.executor;
        if (sourceExecutor == null || !ReferenceEquals(sourceExecutor.currentRoutine, routine))
            return;
        NeuralNPC source = sourceExecutor.neuralNPC;
        if (source == null || ReferenceEquals(source, target) || !Ready(sourceExecutor))
        {
            StopRoutine(routine);
            return;
        }
        if (InConversation(source) || InConversation(target))
            return;

        Vector2Int sourcePosition =
            source.transform.GetVector2IntPosition();
        Vector2Int targetPosition =
            target.transform.GetVector2IntPosition();
        if (!sourcePosition.IsAdjacentOrOnTop(targetPosition))
            return;

        var targetExecutor = target.GetComponent<NPCRoutineExecutor>();
        if (!Ready(targetExecutor) || !sourceExecutor.TryGetComponent(out EntityMover sourceMover)
            || !targetExecutor.TryGetComponent(out EntityMover targetMover))
            return;
        sourceMover.TurnTowards(targetPosition);
        targetMover.TurnTowards(sourcePosition);
        sourceExecutor.pathfindingEntity.ClearPathAndDeclareSuccess();

        string sourceName = source.GetFinalName();
        string targetName = target.GetFinalName();
        string telling = "telling " + targetName + ": \"" + rumorText + "\"";
        string listening = "listening to " + sourceName;
        string hearing = listening + " tell " + target.Pronouns.Him() + ": \"" + rumorText + "\"";
        sourceExecutor.StartOverrideRoutine(new NPCRoutine(
            telling, telling, telling, sourcePosition,
            new RoutineArgument_EndOverrideIf_AfterTurns(10)));
        targetExecutor.StartOverrideRoutine(new NPCRoutine(
            hearing, hearing, listening, targetPosition,
            new RoutineArgument_EndOverrideIf_AfterTurns(11)));

        string memory = sourceName + " told " + targetName + ": \""
            + rumorText + "\".";
        source.AddThingThatHappened(
            memory,
            overwrite: false,
            NeuralNPC.AdvancedMemoryElement.MemoryType.Rumor);
        target.AddThingThatHappened(
            memory,
            overwrite: false,
            NeuralNPC.AdvancedMemoryElement.MemoryType.Rumor);

        StopRoutine(routine);

        Plugin.Log.LogInfo(
            "Completed forced rumor delivery from " + sourceName
            + " to " + targetName + ": \"" + rumorText + "\"");
        NpcRumorReaction.Begin(source, target, rumorText);
        if (UpperNotificationUI.Instance != null)
        {
            UpperNotificationUI.Instance.OneOff(
                sourceName + " delivered the forced rumor to "
                + targetName + ".");
        }
    }

    private static void StopRoutine(NPCRoutine routine)
    {
        NPCRoutineExecutor? executor = routine.executor;
        if (executor == null)
            return;
        if (executor.preOverrideRoutines.Contains(routine)
            || (ReferenceEquals(executor.currentRoutine, routine)
                && executor.preOverrideRoutines.Count > 0))
            executor.StopOverrideRoutine(routine);
    }
}

[HarmonyPatch(typeof(RoutineArgument_PassOnRumor), "Check")]
internal static class ForcedRumorCheckPatch
{
    [HarmonyPrefix]
    [HarmonyPriority(Priority.Last)]
    private static bool ReplaceEligibilityChecksForForcedRumor(
        RoutineArgument_PassOnRumor __instance,
        NPCName ___targetNPCName,
        string ___toTell)
    {
        NPCRoutine? routine = __instance.routine;
        if (!ForcedRumorDelivery.IsForcedRoutine(routine))
            return true;

        if (!NeuralNPC.neuralNPCs.TryGetValue(
                ___targetNPCName, out NeuralNPC target)
            || target == null)
        {
            ForcedRumorDelivery.StopMissingTargetRoutine(routine!);
            return false;
        }

        ForcedRumorDelivery.Complete(routine!, target, ___toTell);
        return false;
    }
}
