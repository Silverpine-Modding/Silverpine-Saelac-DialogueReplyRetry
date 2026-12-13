using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BepInEx;
using HarmonyLib;
using KoboldSharp;
using UnityEngine;

namespace DialogueReplyRetry;

[BepInPlugin(Id, "Dialogue Reply Retry", Plugin.Version)]
[BepInDependency("com.silverpine.novelai-endpoint", BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(Silverpine.ModdingTools.Plugin.PluginGuid, "1.13.1")]
public sealed class Plugin : BaseUnityPlugin
{
    internal const string Id = "Saelac.Silverpine.DialogueReplyRetry";
    internal const string Version = "1.1.1";
    internal static BepInEx.Logging.ManualLogSource Log = null!;
    internal static long Epoch;
    private void Awake()
    {
        Log = Logger;
        var harmony = new Harmony(Id);
        try { harmony.PatchAll(typeof(Plugin).Assembly); }
        catch { harmony.UnpatchSelf(); throw; }
        TransportDiagnostics.Install(harmony);
        Log.LogInfo($"Dialogue Reply Retry {Version} loaded. Automatic transport recovery and group speaker fallback enabled.");
    }
    // Silverpine may destroy the bootstrap host after loading. Keep runtime patches.
    internal static MethodInfo Body(string name) => AccessTools.Method(
        AccessTools.Method(typeof(NeuralNPC), name).GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType,
        "MoveNext");

    internal static Task<ModelOutput> Generate(KoboldClient client, GenParams p)
    {
        if (DialogueWait.Foreground.Value?.IsCancellationRequested == true) throw new TurnGone();
        var box = DialogBox.Instance;
        var speaker = NeuralNPC.currentActiveDialogNeuralNPC;
        if (!p.isDialog || speaker == null || box == null || !box.isOpen || box.endDialogQueued)
            return client.Generate(p);
        long ticket = ++Epoch;
        var roster = NeuralNPC.multiDialogParticipants;
        var members = roster?.ToArray();
        var name = speaker.GetFinalName();
        var elements = speaker.dialogElements;
        var last = elements.LastOrDefault();
        bool Current() => ticket == Epoch && box != null && speaker != null &&
            box == DialogBox.Instance && box.isOpen && !box.endDialogQueued &&
            speaker == NeuralNPC.currentActiveDialogNeuralNPC &&
            ReferenceEquals(roster, NeuralNPC.multiDialogParticipants) &&
            (members == null || roster!.SequenceEqual(members)) &&
            ReferenceEquals(elements, speaker.dialogElements) && ReferenceEquals(last, elements.LastOrDefault()) &&
            InferenceServerSetupHandler.Instance != null && ReferenceEquals(client, InferenceServerSetupHandler.Instance.client);

        // KoboldClient can trim a trailing space or insert model-specific markers
        // into p.prompt. Capture before the FIRST send. Keep request identity for
        // mods that track an existing token budget by GenParams instance.
        var cancel = DialogueWait.Token;
        return RetryLoop.RunWithRecovery(p.prompt, original => {
            p.prompt = original; return DialogueWait.BoundSend(() => client.Generate(p), cancel);
        }, ex => RetryPanel.Ask(name, ex, Current), Current, DialogueWait.Pause, DialogueWait.ReportRetry);
    }
}

[HarmonyPatch(typeof(DialogBox), nameof(DialogBox.CloseBox))]
internal static class ClosePatch
{
    private static void Prefix() => DialogueWait.Invalidate();
}

// The modal blocks pointer clicks. Do not allow a native keyboard submit to
// create a second conversation turn behind it either.
[HarmonyPatch(typeof(DialogBox), nameof(DialogBox.SendInput))]
internal static class InputPatch
{
    private static bool Prefix() => !RetryPanel.Waiting;
}

[HarmonyPatch]
internal static class SendPatch
{
    private static MethodBase TargetMethod() => Plugin.Body("Generate");
    internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var send = AccessTools.Method(typeof(KoboldClient), nameof(KoboldClient.Generate), new[] { typeof(GenParams) });
        var wrapped = AccessTools.Method(typeof(Plugin), nameof(Plugin.Generate));
        int sites = 0;
        foreach (var op in instructions)
        {
            if (op.Calls(send)) { op.opcode = OpCodes.Call; op.operand = wrapped; sites++; }
            yield return op;
        }
        if (sites != 2) throw new InvalidOperationException("Unrecognized NPC dialogue send sites: " + sites);
    }
}

[HarmonyPatch]
internal static class AbandonedTurnPatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        new[] { Plugin.Body("GenerateDialog"), Plugin.Body("GenerateMultiDialog") };

    // If a box was closed or replaced, an old suspended caller must not reopen
    // it, queue an end in the NEW group or roll back the new group's input.
    // Branch to the same leave target as this game's specific error handler.
    internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
    {
        var ops = instructions.ToList();
        var log = AccessTools.Method(typeof(Debug), nameof(Debug.LogError), new[] { typeof(object) });
        int matches = 0;
        for (int i = 0; i < ops.Count; i++)
        {
            if (ops[i].Calls(log) && i + 2 < ops.Count && ops[i+2].opcode == OpCodes.Ldstr &&
                Equals(ops[i+2].operand, "The LLM service has encountered an error: "))
            {
                var end = ops.Skip(i+3).First(op => op.opcode == OpCodes.Leave || op.opcode == OpCodes.Leave_S);
                var ordinary = il.DefineLabel();
                yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(ops[i]).MoveBlocksFrom(ops[i]);
                yield return new CodeInstruction(OpCodes.Isinst, typeof(TurnGone));
                yield return new CodeInstruction(OpCodes.Brfalse_S, ordinary);
                yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Leave, end.operand);
                ops[i].labels.Add(ordinary);
                matches++;
            }
            yield return ops[i];
        }
        if (matches != 1) throw new InvalidOperationException("Unrecognized dialogue failure handler: " + matches);
    }
}
