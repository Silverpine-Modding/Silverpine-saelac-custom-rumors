#nullable enable

using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SilverpineMods.CustomRumors;

[HarmonyPatch(typeof(NeuralNPC), nameof(NeuralNPC.GenerateRumor))]
internal static class RumorGenerationEnablePatch
{
    [HarmonyPrefix]
    private static bool PermitRumorGeneration() =>
        !Plugin.CustomizationsEnabled.Value
        || (Plugin.RumorGenerationEnabled.Value && Plugin.MaximumRumorsPerNpcPerDay.Value != 0);
}

[HarmonyPatch]
internal static class RumorGenerationPatch
{
    private static readonly Type OutputType = AccessTools.Inner(typeof(NeuralNPC), "ModelRumorOutput");
    private static readonly FieldInfo Names = AccessTools.Field(OutputType, "npc_names");
    private static readonly FieldInfo Text = AccessTools.Field(OutputType, "to_tell");
    // FullSerializer leaves the prompt example in place if to_tell is absent.
    private static readonly string? ExampleText =
        Text.GetValue(Activator.CreateInstance(OutputType, nonPublic: true)) as string;

    private static MethodBase TargetMethod()
    {
        var generate = AccessTools.Method(typeof(NeuralNPC), nameof(NeuralNPC.GenerateRumor));
        var machine = generate.GetCustomAttribute<AsyncStateMachineAttribute>();
        return AccessTools.Method(machine.StateMachineType, "MoveNext")
            ?? throw new MissingMethodException("Could not find NeuralNPC.GenerateRumor.MoveNext.");
    }

    internal static bool AcceptOutput(bool parsed, object? output, NeuralNPC npc)
    {
        if (!parsed || output == null)
            return false;
        if (!Plugin.CustomizationsEnabled.Value)
            return true;
        if (!(Names.GetValue(output) is string[] names) || names.Length == 0
            || !(Text.GetValue(output) is string text) || string.IsNullOrWhiteSpace(text)
            || text == ExampleText
            || !DailyRumorCounts.CanCommit(npc))
            return false;
        ConfigurableRumorRoutinePatch.EnsureBucket(RumorManager.Instance, npc.npcName);
        return true;
    }

    internal static void AddTarget(List<NPCName> targets, NPCName target, NeuralNPC source)
    {
        if (!Plugin.CustomizationsEnabled.Value
            || (target != NPCName.None && target != source.npcName && !targets.Contains(target)))
            targets.Add(target);
    }

    private static CodeInstruction Call(Type type, string name) =>
        new(OpCodes.Call, AccessTools.Method(type, name));

    private static CodeInstruction CopyLoad(CodeInstruction load) =>
        new(load.opcode, load.operand);

    // Modify the native state machine in one pass. Keep the native model call,
    // target resolution, save blocking, decision memory and exception handling.
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var generated = AccessTools.Field(typeof(NeuralNPC), "generatedARumorToday");
        var faction = AccessTools.Field(typeof(NeuralNPC), nameof(NeuralNPC.faction));
        var add = AccessTools.Method(typeof(List<NPCName>), nameof(List<NPCName>.Add));
        var enqueue = AccessTools.Method(typeof(RumorManager), nameof(RumorManager.AddRumor));
        int gate = code.FindIndex(i => i.LoadsField(generated));
        int names = code.FindIndex(i => i.LoadsField(Names));
        if (gate < 1 || names < 1 || !code[gate - 1].IsLdloc() || !code[names - 1].IsLdloc())
            throw new InvalidOperationException("Could not identify the native rumor locals.");
        var loadNpc = code[gate - 1];
        var loadOutput = code[names - 1];
        int factions = 0, validation = 0, targets = 0, records = 0;
        for (int i = 0; i < code.Count; ++i)
        {
            CodeInstruction op = code[i];
            if (i == gate)
            {
                yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(op).MoveBlocksFrom(op);
                yield return op;
                yield return Call(typeof(DailyRumorCounts), nameof(DailyRumorCounts.AtLimit));
            }
            else if (op.operand is MethodInfo parse && parse.DeclaringType == typeof(NeuralNPC)
                && parse.Name == nameof(NeuralNPC.TryParseModelOutput) && parse.IsGenericMethod
                && parse.GetGenericArguments()[0] == OutputType)
            {
                yield return op;
                yield return CopyLoad(loadOutput);
                yield return CopyLoad(loadNpc);
                yield return Call(typeof(RumorGenerationPatch), nameof(AcceptOutput));
                validation++;
            }
            else if (i >= 3 && (op.opcode == OpCodes.Beq || op.opcode == OpCodes.Beq_S)
                && code[i - 1].LoadsField(faction) && code[i - 3].LoadsField(faction))
            {
                yield return Call(typeof(Plugin), nameof(Plugin.AreRumorFactionsCompatible))
                    .MoveLabelsFrom(op).MoveBlocksFrom(op);
                op.opcode = OpCodes.Brtrue;
                yield return op;
                factions++;
            }
            else if (op.Calls(add))
            {
                yield return CopyLoad(loadNpc).MoveLabelsFrom(op).MoveBlocksFrom(op);
                yield return Call(typeof(RumorGenerationPatch), nameof(AddTarget));
                targets++;
            }
            else
            {
                yield return op;
                if (op.Calls(enqueue))
                {
                    yield return CopyLoad(loadNpc);
                    yield return Call(typeof(DailyRumorCounts), nameof(DailyRumorCounts.Record));
                    records++;
                }
            }
        }
        if (validation != 1 || factions != 1 || targets != 1 || records != 1)
            throw new InvalidOperationException(
                $"Unexpected native rumor hooks (output {validation}, faction {factions}, target {targets}, queue {records}).");
    }
}
