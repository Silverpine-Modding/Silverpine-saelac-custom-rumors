#nullable enable

using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SilverpineMods.CustomRumors;

internal static class NpcRumorReaction
{
    private const int MaximumAttempts = 2;
    private static readonly char[] LineBreaks = { '\r', '\n', '\u0085', '\u2028', '\u2029' };
    private static readonly Regex Narration = new(@"\*[^*]*\*");
    private static readonly Regex Spaces = new(@"\s+");
    private static readonly Regex ObserverLanguage = new(
        @"\b(overhear(?:d|ing|s)?|observer|onlooker|bystander|spectator|the player|"
        + @"(?:in front of|within earshot of) (?:a |the |that |this )?stranger|"
        + @"(?:others?|some(?:one|body)|any(?:one|body)|no one|nobody|"
        + @"(?:a |the |that |this )?strangers?) (?:else )?(?:can |could |did |might |may |"
        + @"has |have )?(?:hear(?:d|s|ing)?|listen(?:s|ed|ing)? in))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly FieldInfo? VerbosityField =
        AccessTools.Field(typeof(NeuralNPC), "verbosity");
    private static readonly MethodInfo? IsVerbosityLimitedMethod =
        AccessTools.Method(typeof(NeuralNPC), "IsVerbosityLimited");

    internal static void Begin(NeuralNPC source, NeuralNPC recipient, string rumorText)
    {
        if (!Plugin.CustomizationsEnabled.Value || !Plugin.NpcRumorReactionsEnabled.Value
            || !ReactionSession.IsCurrent(source) || !ReactionSession.IsCurrent(recipient)
            || ReferenceEquals(source, recipient) || !ReactionSession.ModelReady)
            return;

        string rumor = ForcedRumorDelivery.NormalizeText(rumorText);
        if (rumor.Length == 0 || ReactionSession.EnqueueIfBusy(source, recipient, rumor))
            return;

        Respond(source, recipient, rumor, ReactionSession.Start(recipient));
    }

    internal static async void Respond(
        NeuralNPC source, NeuralNPC recipient, string rumor, ReactionSession session)
    {
        try
        {
            do
            {
                await RespondOne(source, recipient, rumor, session);
            }
            while (session.TryTake(recipient, out source, out rumor));
        }
        finally
        {
            session.Finish(recipient);
        }
    }

    private static async Task RespondOne(
        NeuralNPC source, NeuralNPC recipient, string rumor, ReactionSession session)
    {
        string sourceName = source.npcName.ToString();
        string recipientName = recipient.npcName.ToString();
        try
        {
            sourceName = source.GetFinalName();
            recipientName = recipient.GetFinalName();
            int? normalConversationWordCap =
                GetNormalConversationWordCap(recipient);
            string response = "";
            string responseForLog = "";
            string rejectionReason = "no response was generated";
            for (int attempt = 1; attempt <= MaximumAttempts; attempt++)
            {
                string rawResponse = await recipient.AskQuestion(
                    BuildPrompt(
                        sourceName,
                        recipientName,
                        rumor,
                        normalConversationWordCap,
                        attempt > 1),
                    deterministic: false,
                    takes: -1,
                    grammar: "root ::= [A-Za-z0-9 .,!?'-]+",
                    targetDialogElements: new List<NeuralNPC.DialogElement>(),
                    isAgenticLoop: true);
                if (!session.IsActive(recipient) || !ReactionSession.IsCurrent(source)
                    || !Plugin.CustomizationsEnabled.Value || !Plugin.NpcRumorReactionsEnabled.Value)
                    return;
                if (TryNormalizeResponse(
                        rawResponse,
                        recipientName,
                        normalConversationWordCap,
                        out response,
                        out rejectionReason))
                {
                    responseForLog = rawResponse.IndexOfAny(LineBreaks) < 0
                        ? response : NormalizeResponseText(rawResponse, recipientName);
                    break;
                }

                Plugin.Log.LogWarning(
                    "Rejected NPC rumor reaction attempt " + attempt + "/"
                    + MaximumAttempts + " for " + recipientName + ": "
                    + rejectionReason + ". Raw response: \""
                    + NormalizeForLog(rawResponse) + "\"");
            }

            if (response.Length == 0)
            {
                throw new InvalidOperationException(
                    "The NPC model did not return a valid private "
                    + "reaction after " + MaximumAttempts + " attempts ("
                    + rejectionReason + ").");
            }

            string feelingMemory = "After hearing the rumor from "
                + sourceName + ", " + recipientName
                + " expressed this feeling about the matter: \""
                + response + "\".";
            recipient.AddThingThatHappened(
                feelingMemory,
                overwrite: false,
                NeuralNPC.AdvancedMemoryElement.MemoryType.Rumor);
            source.AddThingThatHappened(
                feelingMemory,
                overwrite: false,
                NeuralNPC.AdvancedMemoryElement.MemoryType.Rumor);

            Plugin.Log.LogInfo(
                "NPC rumor reaction: " + recipientName + " reacted to "
                + sourceName + "'s rumor \"" + rumor + "\" with \""
                + responseForLog + "\"");
        }
        catch (Exception exception)
        {
            Plugin.Log.LogError(
                "Could not generate " + recipientName
                + "'s private reaction to " + sourceName + "'s rumor: "
                + exception);
        }
    }

    private static string BuildPrompt(
        string sourceName,
        string recipientName,
        string rumor,
        int? normalConversationWordCap,
        bool retry)
    {
        return "This is a private NPC-to-NPC exchange. " + sourceName
            + " privately told " + recipientName + " this rumor: \""
            + rumor + "\". Write " + recipientName
            + "'s immediate response directly to " + sourceName
            + ". Only these two NPCs hear the exchange. Regardless of who may "
            + "be nearby, the player and all other people are not participants "
            + "and must never be addressed or described as watching or "
            + "overhearing it. Respond naturally in character "
            + "as " + recipientName + ", speaking directly to " + sourceName
            + " about the rumor. Express a reaction in the NPC's own voice; "
            + "first-person pronouns are optional. Output only the spoken response: no "
            + "narration, actions, asterisks, quotation marks, speaker label, "
            + "or additional lines."
            + (normalConversationWordCap.HasValue
                ? " Use Silverpine's normal conversation limit for "
                    + recipientName + ": no more than "
                    + normalConversationWordCap.Value + " words."
                : "")
            + (retry
                ? " Your previous answer broke these formatting or privacy "
                    + "rules; answer again using only the required response."
                : "");
    }

    private static bool TryNormalizeResponse(
        string rawResponse,
        string recipientName,
        int? normalConversationWordCap,
        out string response,
        out string rejectionReason)
    {
        response = "";
        rejectionReason = "the response was empty";
        if (string.IsNullOrWhiteSpace(rawResponse))
            return false;

        // Cut the memory text before whitespace cleanup erases line boundaries.
        // Ignore leading blank padding, but retain only the first response line.
        string normalized = NormalizeResponseText(FirstLine(rawResponse), recipientName);
        if (normalized.Length == 0)
            return false;
        if (normalized.Contains('*')
            || normalized.Contains('[')
            || normalized.Contains(']'))
        {
            rejectionReason = "it still contained narration or stage directions";
            return false;
        }
        if (ObserverLanguage.IsMatch(normalized))
        {
            rejectionReason = "it implied that the player or another observer heard the exchange";
            return false;
        }
        if (normalConversationWordCap is int cap && ExceedsWordCap(normalized, cap))
        {
            rejectionReason = "it exceeded Silverpine's normal "
                + cap + "-word conversation limit for this NPC";
            return false;
        }

        response = normalized;
        rejectionReason = "";
        return true;
    }

    internal static string FirstLine(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string text = raw.Trim();
        int newline = text.IndexOfAny(LineBreaks);
        return newline < 0 ? text : text.Substring(0, newline).TrimEnd();
    }

    private static bool ExceedsWordCap(string text, int remaining)
    {
        bool inWord = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
                inWord = false;
            else if (!inWord)
            {
                if (--remaining < 0)
                    return true;
                inWord = true;
            }
        }
        return false;
    }

    internal static string NormalizeResponseText(string text, string recipientName)
    {
        if (text.IndexOf('*') >= 0)
            text = Narration.Replace(text, " ");
        text = Spaces.Replace(text, " ").Trim();
        text = Unquote(text);
        if (text.StartsWith(recipientName, StringComparison.OrdinalIgnoreCase))
        {
            int index = recipientName.Length;
            while (index < text.Length && char.IsWhiteSpace(text[index]))
                index++;
            if (index < text.Length && text[index] == ':')
                text = Unquote(text.Substring(index + 1).Trim());
        }
        return text;
    }

    private static string Unquote(string text) =>
        text.Length >= 2 && ((text[0] == '"' && text[^1] == '"')
            || (text[0] == '“' && text[^1] == '”'))
            ? text.Substring(1, text.Length - 2).Trim() : text;

    private static int? GetNormalConversationWordCap(NeuralNPC recipient)
    {
        try
        {
            bool limited = IsVerbosityLimitedMethod?.Invoke(null, null)
                is true;
            if (limited
                && VerbosityField?.GetValue(recipient) is int verbosity
                && verbosity > 0)
            {
                return verbosity;
            }
        }
        catch (Exception exception)
        {
            Plugin.Log.LogWarning(
                "Could not read Silverpine's normal conversation cap for "
                + recipient.GetFinalName() + ": " + exception.Message);
        }

        return null;
    }

    private static string NormalizeForLog(string response)
    {
        string normalized = ForcedRumorDelivery.NormalizeText(response);
        return normalized.Length <= 300
            ? normalized
            : normalized.Substring(0, 300).TrimEnd() + "...";
    }
}

[HarmonyPatch(typeof(RoutineArgument_PassOnRumor), "Check")]
internal static class NpcRumorReactionPatch
{
    private static readonly ConditionalWeakTable<
        RoutineArgument_PassOnRumor, ReactionMarker> ReactedDeliveries = new();

    // The game writes two rumor memories only on successful delivery. Run
    // immediately after the second write, never on a vetoed or canceled Check.
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var write = AccessTools.Method(typeof(NeuralNPC), nameof(NeuralNPC.AddThingThatHappened));
        var delivered = AccessTools.Method(typeof(NpcRumorReactionPatch), nameof(Delivered));
        int writes = 0;
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (instruction.Calls(write) && ++writes == 2)
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, delivered);
            }
        }
        if (writes != 2)
            throw new InvalidOperationException("Unexpected native rumor delivery memory writes.");
    }

    private static readonly FieldInfo Target =
        AccessTools.Field(typeof(RoutineArgument_PassOnRumor), "targetNPCName");
    private static readonly FieldInfo Text =
        AccessTools.Field(typeof(RoutineArgument_PassOnRumor), "toTell");

    private static void Delivered(RoutineArgument_PassOnRumor argument)
    {
        if (!Plugin.CustomizationsEnabled.Value || !Plugin.NpcRumorReactionsEnabled.Value
            || ReactedDeliveries.TryGetValue(argument, out _))
            return;
        if (NeuralNPC.neuralNPCs.TryGetValue((NPCName)Target.GetValue(argument), out var recipient))
        {
            ReactedDeliveries.Add(argument, new ReactionMarker());
            NpcRumorReaction.Begin(argument.routine.executor.neuralNPC, recipient,
                (string)Text.GetValue(argument));
        }
    }

    private sealed class ReactionMarker { }
}
