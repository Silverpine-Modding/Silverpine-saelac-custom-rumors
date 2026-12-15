#nullable enable

using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SilverpineMods.CustomRumors;

// An AskQuestion completion can arrive after a reload or after a custom slot
// has been reused. Give each recipient a single in-flight request per world.
internal sealed class ReactionSession
{
    private static ConditionalWeakTable<NeuralNPC, ReactionSession> active = new();
    private Queue<(NeuralNPC Source, string Text)>? pending;

    internal static void Reset() => active = new();

    internal static bool IsCurrent(NeuralNPC npc) =>
        npc != null && !SerializationManager.loadingSave && WorldInfoManager.Instance != null
        && NeuralNPC.neuralNPCs.TryGetValue(npc.npcName, out var current)
        && ReferenceEquals(npc, current);

    internal static bool ModelReady =>
        InferenceServerSetupHandler.Instance != null && InferenceServerSetupHandler.Instance.modelLoaded;

    internal static bool IsBusy(NeuralNPC npc) => active.TryGetValue(npc, out _);

    internal static ReactionSession Start(NeuralNPC npc)
    {
        var session = new ReactionSession();
        active.Add(npc, session);
        return session;
    }

    internal static bool EnqueueIfBusy(NeuralNPC source, NeuralNPC npc, string rumor)
    {
        if (!active.TryGetValue(npc, out var session))
            return false;
        session.pending ??= new Queue<(NeuralNPC, string)>();
        session.pending.Enqueue((source, rumor));
        return true;
    }

    internal bool IsActive(NeuralNPC npc) =>
        IsCurrent(npc) && active.TryGetValue(npc, out var session) && ReferenceEquals(this, session);

    internal bool TryTake(NeuralNPC npc, out NeuralNPC source, out string rumor)
    {
        if (pending != null && pending.Count != 0 && IsActive(npc) && ModelReady
            && Plugin.CustomizationsEnabled.Value && Plugin.NpcRumorReactionsEnabled.Value)
        {
            while (pending.Count != 0)
            {
                (source, rumor) = pending.Dequeue();
                if (IsCurrent(source))
                    return true;
            }
        }
        source = null!;
        rumor = "";
        return false;
    }

    internal void Finish(NeuralNPC npc)
    {
        // Player responses share the same session. Hand off any private
        // reactions that arrived while the player was waiting for a reply.
        if (TryTake(npc, out var source, out var rumor))
            NpcRumorReaction.Respond(source, npc, rumor, this);
        else if (active.TryGetValue(npc, out var current) && ReferenceEquals(this, current))
            active.Remove(npc);
    }
}
