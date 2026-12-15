#nullable enable

using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace SilverpineMods.CustomRumors;

[HarmonyPatch(typeof(Player), nameof(Player.GetPlayerAbilities))]
internal static class AddTellRumorAbilityPatch
{
    private static readonly PlayerAbility_TellRumor Ability = new();

    // AbilityUI and the player radial wheel both render GetPlayerAbilities().
    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void AddAbility(List<PlayerAbility> __result)
    {
        if (__result == null || !Plugin.CustomizationsEnabled.Value)
            return;
        foreach (var ability in __result)
            if (ability is PlayerAbility_TellRumor)
                return;
        __result.Add(Ability);
    }
}

internal sealed class PlayerAbility_TellRumor : PlayerAbility
{
    public override string Name => "Tell Rumor";

    protected override string IconPath => "Sprites/Misc/sprite_ui_say";

    protected override void OnUse()
    {
        base.OnUse();
        Player player = Player.Instance;
        if (!IsCurrentPlayer(player) || player.IsInputBlocked())
            return;
        var origin = player.transform.GetVector2IntPosition();
        Targetable.StartTargetingMode(
            candidate => TryGetNearby(candidate, origin, out _),
            target => OnTargetSelected(player, target),
            autoSelectSolitary: true);
    }

    private static bool IsCurrentPlayer(Player player) =>
        Plugin.CustomizationsEnabled.Value && player != null
        && ReferenceEquals(player, Player.Instance) && !player.dead && !SerializationManager.loadingSave;

    private static bool TryGetNearby(GameObject candidate, Vector2Int origin, out NeuralNPC npc)
    {
        npc = null!;
        if (candidate == null || !candidate.TryGetComponent(out npc)
            || !npc.isActiveAndEnabled || !ReactionSession.IsCurrent(npc))
            return false;

        var position = candidate.transform.GetVector2IntPosition();
        int distance = Mathf.Max(Mathf.Abs(position.x - origin.x), Mathf.Abs(position.y - origin.y));
        return (distance <= 1 || (distance == 2
                && MapZone.GetPositionZoneName(position) == MapZone.GetPositionZoneName(origin)))
            && (!candidate.TryGetComponent(out Damagable health) || health.HP > 0);
    }

    private static void OnTargetSelected(Player player, Targetable target)
    {
        if (!IsCurrentPlayer(player) || player.IsInputBlocked())
            return;
        if (target == null)
        {
            Notify("There's nobody close enough to tell a rumor.");
            return;
        }

        if (!target.isActiveAndEnabled
            || !TryGetNearby(target.gameObject, player.transform.GetVector2IntPosition(), out var npc))
        {
            Notify("The selected target cannot receive a rumor.");
            return;
        }
        if (ReactionSession.IsBusy(npc))
        {
            Notify(npc.GetFinalName()
                + " is still considering the previous rumor.");
            return;
        }
        if (!ReactionSession.ModelReady)
        {
            Notify("No AI model has been loaded for the NPC's response.");
            return;
        }
        if (TextInputUI.Instance == null)
        {
            Notify("Silverpine's text input is not ready.");
            return;
        }

        TextInputUI.Instance.Open(
            "What rumor do you want to tell "
                + npc.GetFinalName() + "?",
            text => !string.IsNullOrWhiteSpace(text)
                && ForcedRumorDelivery.NormalizeText(text).Length
                    <= ForcedRumorDelivery.MaximumTextLength,
            text =>
            {
                if (!IsCurrentPlayer(player))
                    return;
                if (npc == null || !TryGetNearby(npc.gameObject,
                    player.transform.GetVector2IntPosition(), out var selected)
                    || !ReferenceEquals(npc, selected))
                    Notify("That NPC is no longer nearby.");
                else if (!ReactionSession.ModelReady || ReactionSession.IsBusy(npc))
                    Notify("The NPC cannot respond right now.");
                else
                    PlayerRumorReaction.Begin(npc, text);
            });
    }

    private static void Notify(string message)
    {
        if (UpperNotificationUI.Instance != null)
            UpperNotificationUI.Instance.OneOff(message);
    }
}

internal static class PlayerRumorReaction
{
    internal static async void Begin(NeuralNPC npc, string rumorText)
    {
        if (!Plugin.CustomizationsEnabled.Value || !ReactionSession.IsCurrent(npc)
            || ReactionSession.IsBusy(npc) || !ReactionSession.ModelReady || Player.Instance == null)
            return;

        var session = ReactionSession.Start(npc);
        string npcName = npc.npcName.ToString();
        try
        {
            string rumor = ForcedRumorDelivery.NormalizeText(rumorText);
            npcName = npc.GetFinalName();
            var player = Player.Instance;
            string playerName = player.playerName;
            string receivedMemory = playerName + " told " + npcName
                + " this rumor: \"" + rumor + "\".";
            npc.AddThingThatHappened(
                receivedMemory,
                overwrite: false,
                NeuralNPC.AdvancedMemoryElement.MemoryType.Rumor);

            if (AnimationHelper.Instance != null)
            {
                AnimationHelper.Instance.SpawnFloatingText(
                    "Thinking...",
                    npc.transform);
            }

            string prompt = playerName + " just told you this rumor: \""
                + rumor + "\". Respond in character on one line. Express how "
                + "you feel about the matter directly to " + playerName
                + ". Do not add a speaker label, narration, stage directions, "
                + "or a second line.";
            string rawResponse = await npc.AskQuestion(
                prompt,
                deterministic: false,
                takes: -1,
                grammar: "root ::= [A-Za-z0-9 .,!?'-]+");
            if (!session.IsActive(npc) || !Plugin.CustomizationsEnabled.Value
                || !ReferenceEquals(player, Player.Instance))
                return;
            string response = NormalizeResponse(rawResponse);
            string memoryLine = NpcRumorReaction.NormalizeResponseText(
                NpcRumorReaction.FirstLine(rawResponse), npcName);
            if (memoryLine.Length == 0)
                throw new InvalidOperationException(
                    "The NPC model returned an empty rumor response.");

            string feelingMemory = "After hearing the rumor from "
                + playerName + ", " + npcName
                + " expressed this feeling about the matter: \""
                + memoryLine + "\".";
            npc.AddThingThatHappened(
                feelingMemory,
                overwrite: false,
                NeuralNPC.AdvancedMemoryElement.MemoryType.Rumor);

            if (UpperNotificationUI.Instance != null)
            {
                UpperNotificationUI.Instance.OneOff(
                    npcName + ": \"" + response + "\"");
            }
            Plugin.Log.LogInfo(
                playerName + " told " + npcName + " a rumor; response: \""
                + response + "\"");
        }
        catch (Exception exception)
        {
            if (!session.IsActive(npc))
                return;
            Plugin.Log.LogError(
                "Could not generate " + npcName
                + "'s response to the player rumor: " + exception);
            if (UpperNotificationUI.Instance != null)
            {
                UpperNotificationUI.Instance.OneOff(
                    npcName + " heard the rumor, but no response was "
                    + "generated.");
            }
        }
        finally
        {
            session.Finish(npc);
        }
    }

    private static string NormalizeResponse(string response)
    {
        string normalized = ForcedRumorDelivery.NormalizeText(response);
        if (normalized.Length >= 2
            && normalized[0] == '"'
            && normalized[^1] == '"')
        {
            normalized = normalized.Substring(1, normalized.Length - 2)
                .Trim();
        }
        return normalized.Length <= 400
            ? normalized
            : normalized.Substring(0, 400).TrimEnd();
    }
}
