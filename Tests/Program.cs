#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using SilverpineMods.CustomRumors;
using UnityEngine;
using Memory = NeuralNPC.AdvancedMemoryElement;

// Run in an isolated process using Silverpine's Mono runtime. No save, live
// config, Unity scene, network connection, or model is needed.
internal static class Program
{
    private static int passed;
    private static int blocks;
    private static int candidateChecks;
    private static readonly Queue<Task<string>> replies = new();
    private static readonly Harmony Fixture = new("customrumors.checks");
    private static readonly FieldInfo Happenings = AccessTools.Field(typeof(NeuralNPC), "thingsThatHappened");
    private static readonly FieldInfo Generated = AccessTools.Field(typeof(NeuralNPC), "generatedARumorToday");
    private static readonly FieldInfo Turn = AccessTools.Field(typeof(WorldInfoManager), "<TotalTurnCount>k__BackingField");

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("FAIL " + name);
        passed++;
        Console.WriteLine("PASS " + name);
    }

    private static T Shell<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
    private static void Bind(string name, object value) =>
        AccessTools.Property(typeof(Plugin), name).SetValue(null, value);
    private static void Stub(Type type, string name, string prefix, params Type[] args) =>
        Fixture.Patch(AccessTools.Method(type, name, args.Length == 0 ? null : args),
            prefix: new HarmonyMethod(typeof(Program), prefix));

    private static bool EmptyAssets(ref UnityEngine.Object[] __result)
    { __result = Array.Empty<UnityEngine.Object>(); return false; }
    private static bool Skip() => false;
    private static bool SaveBlock(bool state) { blocks += state ? 1 : -1; return false; }
    private static bool Relationship(ref string __result) { __result = "Friends"; return false; }
    private static bool Prompt(ref Task<string> __result) { __result = Task.FromResult("Test"); return false; }
    private static bool NextReply(ref Task<string> __result) { __result = replies.Dequeue(); return false; }
    private static bool Equal(UnityEngine.Object x, UnityEngine.Object y, ref bool __result)
    { __result = ReferenceEquals(x, y); return false; }
    private static bool Different(UnityEngine.Object x, UnityEngine.Object y, ref bool __result)
    { __result = !ReferenceEquals(x, y); return false; }

    private static NeuralNPC Npc(NPCName id)
    {
        var npc = Shell<NeuralNPC>();
        npc.npcName = id;
        npc.dialogElements = new();
        Happenings.SetValue(npc, new List<Memory>());
        NeuralNPC.neuralNPCs[id] = npc;
        return npc;
    }

    private static List<Memory> Memories(NeuralNPC npc) => (List<Memory>)Happenings.GetValue(npc);

    private static void Configure()
    {
        Stub(typeof(Resources), "LoadAll", nameof(EmptyAssets), typeof(string), typeof(Type));
        Stub(typeof(UnityEngine.Object), "op_Equality", nameof(Equal));
        Stub(typeof(UnityEngine.Object), "op_Inequality", nameof(Different));
        Stub(typeof(Debug), "Log", nameof(Skip), typeof(object));
        Stub(typeof(Debug), "LogError", nameof(Skip), typeof(object));
        Stub(typeof(SaveUI), "SetSaveBlock", nameof(SaveBlock));
        Stub(typeof(NeuralNPC), "GetNPCRelationshipString", nameof(Relationship));
        Stub(typeof(NeuralNPC), "GetCombinedPrompt", nameof(Prompt));
        Stub(typeof(NeuralNPC), "IsVerbosityLimited", nameof(Skip));
        Stub(typeof(InferenceServerSetupHandler), "GenerateLowTemp", nameof(NextReply));
        string sandbox = Path.GetDirectoryName(typeof(Program).Assembly.Location)!;
        AccessTools.Field(typeof(BepInEx.Paths), "<BepInExConfigPath>k__BackingField")
            .SetValue(null, Path.Combine(sandbox, "HeadlessBepInEx.cfg"));
        var cfg = new ConfigFile(Path.Combine(sandbox, "HeadlessRumors.cfg"), false)
            { SaveOnConfigSet = false };
        Bind("Settings", cfg);
        Bind("Log", new ManualLogSource("Rumor checks"));
        Bind("CustomizationsEnabled", cfg.Bind("Test", "Enabled", true));
        Bind("RumorGenerationEnabled", cfg.Bind("Test", "Generate", true));
        Bind("AllowCrossFactionRumors", cfg.Bind("Test", "CrossFaction", false));
        Bind("MaximumRumorsPerNpcPerDay", cfg.Bind("Test", "Limit", 2));
        Bind("DailyLimitSemanticsVersion", cfg.Bind("Test", "Migration", 0));
        Bind("NpcRumorReactionsEnabled", cfg.Bind("Test", "Reactions", true));
        WorldInfoManager.Instance = Shell<WorldInfoManager>();
        SaveUI.Instance = Shell<SaveUI>();
        InferenceServerSetupHandler.Instance = Shell<InferenceServerSetupHandler>();
        InferenceServerSetupHandler.Instance.modelLoaded = true;
        RumorManager.Instance = Shell<RumorManager>();
        AccessTools.Field(typeof(RumorManager), "rumors").SetValue(RumorManager.Instance,
            new Dictionary<NPCName, List<Rumor>>());
        var harmony = new Harmony(Plugin.PluginGuid);
        harmony.PatchAll(typeof(Plugin).Assembly);
        Check(harmony.GetPatchedMethods().Count() == 5, "all five native hook targets patched");
        DailyRumorCounts.RegisterPersistence();
        Console.WriteLine("Loaded Modding Tools " + typeof(Silverpine.ModdingTools.ModdingToolsMenu)
            .Assembly.GetName().Version);
    }

    private static void CheckMigration()
    {
        void Load(string contents, int limit, int marker, int expected, string name)
        {
            File.WriteAllText(Plugin.Settings.ConfigFilePath, contents);
            Plugin.DailyLimitSemanticsVersion.Value = marker;
            Plugin.MaximumRumorsPerNpcPerDay.Value = limit;
            Plugin.MigrateDailyLimitSemantics(Plugin.ReadLegacyUnlimitedSetting());
            Check(Plugin.MaximumRumorsPerNpcPerDay.Value == expected
                && Plugin.DailyLimitSemanticsVersion.Value == 2, name);
        }
        const string zero = "[Generation]\nMaximumRumorsPerNpcPerDay = 0\n";
        Load(zero, 0, 0, 0, "explicit zero without a migration marker stays disabled");
        Load("## Settings file was created by plugin Custom Rumors v1.2.0\n" + zero,
            0, 0, -1, "legacy v1.2 zero migrates to unlimited");
        Load("[Generation]\nAllowMultipleRumorsPerNpcPerDay = true\n", 1, 0, -1,
            "legacy multiple setting migrates to unlimited");
        Load(zero + "AllowMultipleRumorsPerNpcPerDay = true\n", 0, 2, 0,
            "explicit migrated limit takes precedence over obsolete boolean");
    }

    private static void CheckGeneration(NeuralNPC sender, NeuralNPC target)
    {
        const string output = "{\"npc_names\":[\"Aldric\",\"Rosalyn\",\"Rosalyn\"],\"to_tell\":\"A new rumor\"}";
        var manager = RumorManager.Instance;
        var cap = Plugin.MaximumRumorsPerNpcPerDay;
        cap.Value = 0;
        sender.GenerateRumor();
        Check(blocks == 0 && Memories(sender).Count == 0, "disabled generation bypasses inference");
        cap.Value = 2;
        target.faction = Faction.Capital;
        replies.Enqueue(Task.FromResult(output));
        sender.GenerateRumor();
        Check(replies.Count == 0 && blocks == 0 && !manager.HasRumor(sender.npcName),
            "cross-faction off and self-target filtered");
        Plugin.AllowCrossFactionRumors.Value = true;
        replies.Enqueue(Task.FromResult("{\"npc_names\":null,\"to_tell\":\"No one\"}"));
        sender.GenerateRumor();
        replies.Enqueue(Task.FromResult("{\"npc_names\":[\"Rosalyn\"],\"to_tell\":null}"));
        sender.GenerateRumor();
        Check(!manager.HasRumor(sender.npcName) && Memories(sender).Count == 0 && blocks == 0,
            "incomplete model output does not consume a slot");
        replies.Enqueue(Task.FromResult("{\"npc_names\":[\"Rosalyn\"]}"));
        sender.GenerateRumor();
        Check(!manager.HasRumor(sender.npcName) && Memories(sender).Count == 0 && blocks == 0,
            "missing to_tell never queues the game's example rumor");
        replies.Enqueue(Task.FromResult(output));
        sender.GenerateRumor();
        Check(manager.GetRumor(sender.npcName).targetNPCNames.SequenceEqual(new[]{target.npcName})
            && Memories(sender).Count == 1, "cross-faction on, one copy per non-self recipient");
        var request = new TaskCompletionSource<string>();
        replies.Enqueue(request.Task);
        sender.GenerateRumor();
        replies.Enqueue(Task.FromResult(output));
        sender.GenerateRumor();
        request.SetResult(output);
        sender.GenerateRumor();
        Check(Memories(sender).Count == 2 && blocks == 0 && DailyRumorCounts.AtLimit(sender, true),
            "overlapping native generations honor the cap and release save blocks");
        cap.Value = -1;
        for (int i = 0; i < 30; i++)
        {
            replies.Enqueue(Task.FromResult(output));
            sender.GenerateRumor();
        }
        Check(blocks == 0 && replies.Count == 0 && Memories(sender).Count == 25, "unlimited generation beyond native memory window");
        cap.Value = 32;
        var snapshot = (string)AccessTools.Method(typeof(DailyRumorCounts), "Capture").Invoke(null, null);
        DailyRumorCounts.Reset();
        Check(!DailyRumorCounts.AtLimit(sender, true), "legacy saves recover available decision memories");
        AccessTools.Method(typeof(DailyRumorCounts), "Restore").Invoke(null, new object[]{snapshot});
        Check(DailyRumorCounts.AtLimit(sender, true), "companion recovers all 32 decisions");
        CheckCompanion(sender);
        cap.Value = 33;
        manager.AddRumor(sender.npcName, new Rumor("manual", new List<NPCName>{target.npcName}));
        Check(!DailyRumorCounts.AtLimit(sender, true), "manual queue entries do not count");
        Turn.SetValue(WorldInfoManager.Instance, 2880);
        sender.OnNewDay(1);
        cap.Value = 2;
        Check(!DailyRumorCounts.AtLimit(sender, false), "new day clears counts");
        var sample = new List<Memory> {
            new(2879,"Aldric decided to later tell someone.", Memory.MemoryType.Default),
            new(2880,"Aldric decided to later tell someone.", Memory.MemoryType.Default),
            new(2881,"Aldric decided to later tell someone.", Memory.MemoryType.Rumor),
            new(2882,"Rosalyn decided to later tell someone.", Memory.MemoryType.Default)
        };
        Check(DailyRumorCounts.CountDecisions(sample, 1, "Aldric") == 1, "only this NPC's same-day decision memories count");
        Check(!DailyRumorCounts.AtLimit(sender, (bool)Generated.GetValue(sender)), "native daily flag resets");
    }

    private static void CheckCompanion(NeuralNPC sender)
    {
        var api = typeof(Silverpine.ModdingTools.ModdingToolsMenu).Assembly
            .GetType("Silverpine.ModdingTools.ModSaveData");
        if (api == null)
            return;
        string path = Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location)!, "TestWorld.bin");
        File.WriteAllText(path, "Isolated companion fixture");
        AccessTools.Method(api, "AfterSave").Invoke(null, new object[]{path});
        AccessTools.Method(api, "BeforeLoad").Invoke(null, new object[]{path});
        Check(!DailyRumorCounts.AtLimit(sender, true), "Modding Tools clears counters before load");
        AccessTools.Method(api, "AfterLoad").Invoke(null, null);
        Check(DailyRumorCounts.AtLimit(sender, true), "Modding Tools round-trips the full count in a companion");
    }

    private static void CheckReactions(NeuralNPC sender, NeuralNPC recipient)
    {
        var normalize = AccessTools.Method(typeof(NpcRumorReaction), "TryNormalizeResponse");
        string? Validate(string raw, int? cap = null)
        {
            object?[] args = {raw, "Rosalyn", cap, null, null};
            return (bool)normalize.Invoke(null, args) ? (string)args[3]! : null;
        }
        const string dialogue = "Hmph. A fool and his money are soon parted. Thank you for the warning, Brier.";
        foreach (var separator in new[] { "\n", "\r", "\r\n", "\u0085", "\u2028", "\u2029" })
            Check(Validate("\n Rosalyn: \"" + dialogue + "\"" + separator + "Emotion: worried", 15) == dialogue,
                "only first spoken line saved, separator " + (int)separator[0]);
        Check(Validate(dialogue, 14) == null && Validate(dialogue, 15) == dialogue, "normal conversation word cap boundary");
        Check(Validate("*nods* Thank you.") == "Thank you." && Validate("[nods] Thanks.") == null
            && Validate("*nods*\nEmotion: happy") == null, "narration and empty-line handling");
        Check(Validate("That stranger sounds dangerous.") != null
            && Validate("In front of a stranger?") == null && Validate("You overhear Rosalyn.") == null
            && Validate("Someone else might hear.") == null, "observer phrasing versus rumor subject");
        Memories(sender).Clear();
        var pending = new TaskCompletionSource<string>();
        replies.Enqueue(pending.Task);
        replies.Enqueue(Task.FromResult("Thank you."));
        NpcRumorReaction.Begin(sender, recipient, "first");
        NpcRumorReaction.Begin(sender, recipient, "second");
        Check(replies.Count == 1 && ReactionSession.IsBusy(recipient), "one active request per recipient");
        pending.SetResult("Rosalyn: Please be careful.\nEmotion: worried");
        Check(replies.Count == 0 && !ReactionSession.IsBusy(recipient)
            && Memories(sender).Count == 2 && Memories(recipient).Count == 2
            && Memories(sender)[0].memory.Contains("Please be careful.") && !Memories(sender)[0].memory.Contains("Emotion:"),
            "queued reactions complete in order and both NPCs remember spoken text");
        var old = new TaskCompletionSource<string>();
        replies.Enqueue(old.Task);
        NpcRumorReaction.Begin(sender, recipient, "old save");
        ReactionSession.Reset();
        old.SetResult("This must not be saved.");
        Check(Memories(sender).Count == 2 && Memories(recipient).Count == 2, "late completion ignored after load");
    }

    private static void CheckDeliveryHook(NeuralNPC sender, NeuralNPC recipient)
    {
        var hook = AccessTools.Method(typeof(NpcRumorReactionPatch), "Delivered");
        var executor = Shell<NPCRoutineExecutor>();
        executor.neuralNPC = sender;
        var routine = new NPCRoutine { executor = executor };
        var argument = new RoutineArgument_PassOnRumor(recipient.npcName, "one delivery");
        routine.AddRoutineArgument(argument);
        var args = new object[] {argument};
        int count = Memories(recipient).Count;
        Plugin.NpcRumorReactionsEnabled.Value = false;
        hook.Invoke(null, args);
        Check(!ReactionSession.IsBusy(recipient) && Memories(recipient).Count == count,
            "disabled private reactions skip delivery handling");
        Plugin.NpcRumorReactionsEnabled.Value = true;
        replies.Enqueue(Task.FromResult("You overhear a secret."));
        replies.Enqueue(Task.FromResult("A useful warning."));
        hook.Invoke(null, args);
        hook.Invoke(null, args);
        Check(replies.Count == 0 && Memories(recipient).Count == count + 1
            && Memories(sender).Last().memory.Contains("A useful warning."),
            "only one private reaction per delivery after retrying observer narration");
        var delayed = new TaskCompletionSource<string>();
        replies.Enqueue(delayed.Task);
        NpcRumorReaction.Begin(sender, recipient, "disabled while waiting");
        Plugin.NpcRumorReactionsEnabled.Value = false;
        delayed.SetResult("Canceled.");
        Check(!ReactionSession.IsBusy(recipient) && Memories(recipient).Count == count + 1,
            "disabling private reactions discards an outstanding answer");
        Plugin.NpcRumorReactionsEnabled.Value = true;
    }

    private static void CheckPlayer(NeuralNPC sender, NeuralNPC recipient)
    {
        Player.Instance = Shell<Player>();
        Player.Instance.playerName = "Kay";
        Memories(recipient).Clear();
        Memories(sender).Clear();
        var player = new TaskCompletionSource<string>();
        replies.Enqueue(player.Task);
        replies.Enqueue(Task.FromResult("That surprises me."));
        PlayerRumorReaction.Begin(recipient, "My news");
        NpcRumorReaction.Begin(sender, recipient, "Their news");
        Check(ReactionSession.IsBusy(recipient) && Memories(recipient).Count == 1
            && replies.Count == 1, "a player response and an NPC response cannot run concurrently");
        player.SetResult("Rosalyn: Please be careful, Kay.\r\nEmotion: worried");
        Check(Memories(recipient).Count == 3 && Memories(sender).Count == 1 && replies.Count == 0
            && !ReactionSession.IsBusy(recipient), "pending private reaction runs after the player reply");
        Check(Memories(recipient)[1].memory.EndsWith("\"Please be careful, Kay.\"."),
            "player memory keeps one spoken line without duplicate speaker or emotion");
        var delayed = new TaskCompletionSource<string>();
        replies.Enqueue(delayed.Task);
        PlayerRumorReaction.Begin(recipient, "second rumor");
        int count = Memories(recipient).Count;
        ReactionSession.Reset();
        delayed.SetResult("Too late");
        Check(Memories(recipient).Count == count && !ReactionSession.IsBusy(recipient),
            "player response arriving after reload is ignored");
        replies.Enqueue(Task.FromException<string>(new Exception("simulated model failure")));
        PlayerRumorReaction.Begin(recipient, "retry later");
        Check(!ReactionSession.IsBusy(recipient), "model failure releases the recipient");
    }

    private static bool Candidate(NPCName name, ref Vector2Int position, ref NeuralNPC? __result)
    {
        candidateChecks++;
        position = new Vector2Int(name == NPCName.Darian ? 4 : 1, 0);
        __result = NeuralNPC.neuralNPCs.TryGetValue(name, out var npc) && !npc.sleeping ? npc : null;
        return false;
    }

    private static bool SimulateFailure(NPCRoutineExecutor __instance)
    {
        __instance.preOverrideRoutines.AddFirst(__instance.currentRoutine);
        throw new InvalidOperationException("OnUnset failed");
    }

    private static void CheckDelivery(NeuralNPC sender, NeuralNPC recipient)
    {
        Stub(typeof(ConfigurableRumorRoutinePatch), "GetEligibleRecipient", nameof(Candidate));
        var executor = Shell<NPCRoutineExecutor>();
        executor.neuralNPC = sender;
        executor.preOverrideRoutines = new();
        executor.currentRoutine = new NPCRoutine();
        var darian = Npc(NPCName.Darian);
        var waiting = new Rumor("waiting", new List<NPCName>{recipient.npcName});
        var next = new Rumor("available", new List<NPCName>{darian.npcName, darian.npcName, recipient.npcName});
        var queue = new List<Rumor> {new("empty", new()), waiting, next};
        recipient.sleeping = true;
        var selected = ConfigurableRumorRoutinePatch.SelectRoutine(executor, queue, true, false, default);
        Check(selected?.targetPosition.x == 4 && queue.SequenceEqual(new[]{waiting, next})
            && next.targetNPCNames.SequenceEqual(new[]{recipient.npcName}),
            "scheduler prunes empty entries, preserves sleepers and chooses a later available target");
        Check(candidateChecks == 2, "repeated unavailable recipients are checked only once per pass");
        recipient.sleeping = false;
        next.targetNPCNames.Insert(0, darian.npcName);
        selected = ConfigurableRumorRoutinePatch.SelectRoutine(executor, queue, false, true, default);
        Check(selected?.targetPosition.x == 4 && queue.Count == 2 && waiting.targetNPCNames.Count == 1,
            "early delivery can select only Darian even when another recipient is closer");
        selected = ConfigurableRumorRoutinePatch.SelectRoutine(executor, queue, true, true, default);
        Check(selected?.activity.Contains("waiting") == true && queue.SequenceEqual(new[]{next}),
            "previously sleeping recipient regains priority");
        next.targetNPCNames.Insert(0, darian.npcName);
        selected = ConfigurableRumorRoutinePatch.SelectRoutine(executor, queue, true, true, default);
        Check(selected?.targetPosition.x == 1 && next.targetNPCNames.SequenceEqual(new[]{darian.npcName}),
            "nearest target wins regardless of list order");
        Player.Instance = Shell<Player>();
        Player.Instance.playerName = "Test";
        var from = recipient.npcName;
        var to = sender.npcName;
        Check(!ForcedRumorDelivery.TryQueue(from, from, "same", out _)
            && !ForcedRumorDelivery.TryQueue(from, to, "  ", out _)
            && !ForcedRumorDelivery.TryQueue(from, to, new string('a', 1001), out _)
            && !ForcedRumorDelivery.TryQueue(NPCName.None, to, "missing", out _),
            "manual queue rejects invalid text and NPC pairs");
        Check(ForcedRumorDelivery.TryQueue(from, to, "  selected\nrumor  ", out _)
            && RumorManager.Instance.GetRumor(from).toTell == "selected rumor"
            && !DailyRumorCounts.AtLimit(recipient, false),
            "manual queue handles new sender buckets and normalizes text without using a slot");
        DialogBox.Instance = Shell<DialogBox>();
        NeuralNPC.currentActiveDialogNeuralNPC = sender;
        Check(!ForcedRumorDelivery.InConversation(sender), "closed dialog does not block the last speaker");
        DialogBox.Instance.isOpen = true;
        Check(ForcedRumorDelivery.InConversation(sender), "live conversation protects the current speaker");
        NeuralNPC.currentActiveDialogNeuralNPC = null;
        NeuralNPC.multiDialogParticipants = new() { sender };
        Check(!ForcedRumorDelivery.TryStart(from, to, "test", out var reason)
            && reason.Contains("conversation"), "forced delivery respects multi-NPC dialogue");
        NeuralNPC.multiDialogParticipants = null;
        DialogBox.Instance.isOpen = false;
        var forced = new NPCRoutine { id = ForcedRumorDelivery.RoutineId };
        forced.AddRoutineArgument(new RoutineArgument_PassOnRumor(to, "round trip"));
        using var stream = new MemoryStream();
        forced.Serialize(new BinaryWriter(stream));
        stream.Position = 0;
        var restored = new NPCRoutine();
        restored.Deserialize(new BinaryReader(stream));
        Check(ForcedRumorDelivery.IsForcedRoutine(restored)
            && restored.GetRoutineArgument<RoutineArgument_PassOnRumor>() != null,
            "native serialization preserves the forced marker and argument");
        Stub(typeof(NPCRoutineExecutor), "StartOverrideRoutine", nameof(SimulateFailure));
        var original = executor.currentRoutine;
        var oldTop = executor.preOverrideRoutines.AddFirst(new NPCRoutine());
        bool failed = false;
        try { ForcedRumorDelivery.StartDelivery(executor, forced); }
        catch (InvalidOperationException) { failed = true; }
        Check(failed && executor.currentRoutine == original && executor.preOverrideRoutines.First == oldTop,
            "failed delivery undoes only the newly pushed routine");
    }

    private static void CheckRoster()
    {
        var window = Shell<CustomRumorsWindow>();
        var type = window.GetType();
        foreach (string name in new[]{"options", "loadedNpcs"})
        {
            var field = AccessTools.Field(type, name);
            field.SetValue(window, Activator.CreateInstance(field.FieldType));
        }
        var refresh = AccessTools.Method(type, "RefreshRoster");
        refresh.Invoke(window, null);
        var options = (System.Collections.IDictionary)AccessTools.Field(type, "options").GetValue(window);
        var source = AccessTools.Field(type, "sourceName");
        var target = AccessTools.Field(type, "targetName");
        var selected = (NPCName)target.GetValue(window);
        var original = options[selected];
        refresh.Invoke(window, null);
        Check(ReferenceEquals(options[selected], original), "stable roster reuses the formatted NPC entries");
        Npc(selected);
        refresh.Invoke(window, null);
        Check(source.GetValue(window) != null && target.GetValue(window) == null,
            "reused NPC slot clears only the affected selection");
    }

    private static void MeasureFollowerChecks(NPCRoutineExecutor executor)
    {
        // Unity Mono's allocation counter returns zero even for the reference
        // implementation, so compare warmed timings without a machine-specific threshold.
        bool Original() => executor.GetCurrentAndPreOverrideRoutines().Any(r =>
            r.TryGetRoutineArgument<IFollowingPlayerNPCRoutineArgument>(out var arg) && arg.IsFollowingPlayer());
        long Measure(bool current)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < 10000; ++i)
                if (!(current ? ConfigurableRumorRoutinePatch.IsFollowing(executor) : Original()))
                    throw new Exception("Follower missed");
            return System.Diagnostics.Stopwatch.GetTimestamp() - start;
        }
        Measure(false);
        Measure(true);
        var before = new long[9];
        var after = new long[9];
        for (int i = 0; i < before.Length; ++i)
        {
            before[i] = Measure(false);
            after[i] = Measure(true);
        }
        Array.Sort(before);
        Array.Sort(after);
        double ms = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        Console.WriteLine($"Measured 10,000 follower checks (median): {before[4] * ms:F2} ms before, {after[4] * ms:F2} ms after.");
    }

    private static void CheckScheduling(NeuralNPC sender)
    {
        Check(!Plugin.RollPercent(0) && Plugin.RollPercent(100), "chance endpoints need no random roll");
        Check(Plugin.IsDeliveryHourAllowed(NPCName.Darian, 7, 8, 22, true)
            && !Plugin.IsDeliveryHourAllowed(NPCName.Darian, 7, 8, 22, false)
            && !Plugin.IsDeliveryHourAllowed(NPCName.Aldric, 7, 8, 22, true)
            && !Plugin.IsDeliveryHourAllowed(NPCName.Darian, 23, 8, 22, true),
            "Darian early exception only");
        Check(Plugin.IsDeliveryHourAllowed(NPCName.Aldric, 22, 22, 6, false)
            && Plugin.IsDeliveryHourAllowed(NPCName.Aldric, 6, 22, 6, false)
            && !Plugin.IsDeliveryHourAllowed(NPCName.Darian, 12, 22, 6, true), "overnight boundaries");
        var invalid = new Rumor("old", new List<NPCName>{sender.npcName, NPCName.None});
        var valid = new Rumor("new", new List<NPCName>{NPCName.Rosalyn, NPCName.Rosalyn, NPCName.Darian});
        Check(ConfigurableRumorRoutinePatch.IsInvalid(invalid, sender.npcName)
            && !ConfigurableRumorRoutinePatch.IsInvalid(valid, sender.npcName), "invalid and viable queue entries");
        var queue = new List<Rumor>{valid};
        ConfigurableRumorRoutinePatch.ConsumeTarget(queue, 0, sender.npcName, NPCName.Rosalyn);
        Check(valid.targetNPCNames.SequenceEqual(new[]{NPCName.Darian}), "one delivery removes duplicate recipients only");
        ConfigurableRumorRoutinePatch.ConsumeTarget(queue, 0, sender.npcName, NPCName.Darian);
        Check(queue.Count == 0, "finished rumor leaves queue");
        var executor = Shell<NPCRoutineExecutor>();
        executor.currentRoutine = new NPCRoutine();
        executor.preOverrideRoutines = new();
        Check(!ConfigurableRumorRoutinePatch.IsFollowing(executor), "ordinary routine remains eligible");
        var suspended = new NPCRoutine();
        suspended.AddRoutineArgument(new RoutineArgument_Following());
        executor.preOverrideRoutines.AddFirst(suspended);
        Check(ConfigurableRumorRoutinePatch.IsFollowing(executor), "suspended follower detected");
        MeasureFollowerChecks(executor);
        var actions = new List<PlayerAbility>{new PlayerAbility_Say()};
        var inject = AccessTools.Method(typeof(AddTellRumorAbilityPatch), "AddAbility");
        inject.Invoke(null, new object[]{actions});
        inject.Invoke(null, new object[]{actions});
        Check(actions.Count == 2 && actions.Last().Name == "Tell Rumor", "single action after native actions");
        Plugin.CustomizationsEnabled.Value = false;
        actions.Clear();
        inject.Invoke(null, new object[]{actions});
        Check(actions.Count == 0 && !Plugin.IsCrossFactionRumorBypassEnabled(), "master switch restores native menus and faction rules");
        Check(!ForcedRumorDelivery.TryQueue(sender.npcName, NPCName.Rosalyn, "test", out _)
            && !ForcedRumorDelivery.TryStart(sender.npcName, NPCName.Rosalyn, "test", out _),
            "master switch blocks new manual rumors");
    }

    public static int Main()
    {
        try
        {
            Configure();
            var sender = Npc(NPCName.Aldric);
            var recipient = Npc(NPCName.Rosalyn);
            CheckMigration();
            CheckGeneration(sender, recipient);
            CheckReactions(sender, recipient);
            CheckDeliveryHook(sender, recipient);
            CheckPlayer(sender, recipient);
            CheckDelivery(sender, recipient);
            CheckRoster();
            CheckScheduling(sender);
            Console.WriteLine(passed + " checks passed.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
