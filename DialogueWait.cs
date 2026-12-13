using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using KoboldSharp;
using UnityEngine;

namespace DialogueReplyRetry;

internal static class DialogueWait
{
    private static CancellationTokenSource lifetime = new();
    internal static CancellationToken Token => lifetime.Token;
    internal static readonly AsyncLocal<CancellationToken?> Foreground = new();
    private static int pendingSends;
    internal static bool HasPendingSend => pendingSends > 0;
    internal static void CheckScope()
    {
        if (Foreground.Value?.IsCancellationRequested == true) throw new TurnGone();
    }
    internal static async Task<T> BoundSend<T>(Func<Task<T>> send, CancellationToken token)
    {
        if (token.IsCancellationRequested) throw new TurnGone();
        ++pendingSends;
        try { return await RecoveryPolicy.Bound(send(), token); }
        finally { if (token == Token) --pendingSends; }
    }
    internal static void Invalidate()
    {
        ++Plugin.Epoch;
        var old = lifetime;
        lifetime = new CancellationTokenSource();
        pendingSends = 0;
        old.Cancel(); old.Dispose();
        RetryPanel.Dismiss();
    }
    internal static Task Pause() => Task.Delay(1000);
    internal static void ReportRetry(Exception ex) => Plugin.Log.LogWarning(
        "Dialogue model request failed (" + ex.GetType().Name + "); retrying the same request once.");

    internal static Task<ModelOutput> Utility(KoboldClient client, GenParams p)
    {
        var scope = Foreground.Value;
        if (scope == null) return client.Generate(p);
        var token = scope.Value;
        if (token.IsCancellationRequested) throw new TurnGone();
        var box = DialogBox.Instance;
        if (box == null || !box.isOpen || box.endDialogQueued || NeuralNPC.currentActiveDialogNeuralNPC == null)
            return client.Generate(p);
        string original = p.prompt;
        bool Current() => !token.IsCancellationRequested && box != null && box == DialogBox.Instance &&
            box.isOpen && !box.endDialogQueued;
        return RecoveryPolicy.Once(() => { p.prompt = original; return BoundSend(() => client.Generate(p), token); },
            Current, Pause, ReportRetry);
    }

    internal static void OfferLeave(DialogBox box, string message)
    {
        Invalidate();
        box.DisplayText(message, _ => {}, new List<UpperButtonOption>());
        box.QueueDialogEnd();
    }
}

// AsyncLocal flows across awaits, unlike a global "dialogue is open" flag.
// Unrelated simultaneous background generations do not inherit retry policy.
// Start at generation/selection, never at TriggerDialog or TriggerMultiDialog.
// Their state machines jump over the built-in portrait lookup after claiming
// custom art; re-emitting those exception exits can overwrite the custom sprite.
[HarmonyPatch]
internal static class ForegroundPatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        new[]{"GenerateDialog","GenerateMultiDialog","OnMultiInputCallback","GetNextMultiSpeaker"}
            .Select(name => (MethodBase)AccessTools.Method(typeof(NeuralNPC),name));
    private static void Prefix(out CancellationToken? __state)
    {
        __state = DialogueWait.Foreground.Value;
        DialogueWait.Foreground.Value = __state ?? DialogueWait.Token;
    }
    private static void Finalizer(CancellationToken? __state) => DialogueWait.Foreground.Value = __state;
}

// These may be spawned from a live turn but must never retry or cancel a trade,
// a world event or a rumor as part of that turn.
[HarmonyPatch]
internal static class BackgroundPatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        new[]{"QueryNPCFunctions","BroadcastOverheardConversation"}.Select(n=>(MethodBase)AccessTools.Method(typeof(NeuralNPC),n));
    private static void Prefix(out CancellationToken? __state)
    { __state=DialogueWait.Foreground.Value; DialogueWait.Foreground.Value=null; }
    private static void Finalizer(CancellationToken? __state) => DialogueWait.Foreground.Value=__state;
}

// Some utility helpers absorb failures (e.g. optional expression lookups).
// Check the owning turn on resumption before native code can publish a stale
// reply or start the next step after the player has abandoned this wait.
[HarmonyPatch]
internal static class ResumePatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        new[]{"GenerateDialog","GenerateMultiDialog","OnMultiInputCallback"}
            .Select(n=>(MethodBase)Plugin.Body(n));
    internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int sites=0;
        foreach(var op in instructions)
        {
            yield return op;
            if(op.operand is MethodInfo m && m.Name=="GetResult" &&
               m.DeclaringType?.Namespace=="System.Runtime.CompilerServices" && m.DeclaringType.Name.StartsWith("TaskAwaiter",StringComparison.Ordinal))
            { yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(DialogueWait),nameof(DialogueWait.CheckScope))); sites++; }
        }
        if(sites==0)throw new InvalidOperationException("Unrecognized dialogue awaits");
    }
}

[HarmonyPatch]
internal static class UtilitySendPatch
{
    private static MethodBase TargetMethod() => AccessTools.Method(
        AccessTools.Method(typeof(InferenceServerSetupHandler),"GenerateLowTemp")
            .GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType,"MoveNext");
    internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var send=AccessTools.Method(typeof(KoboldClient),nameof(KoboldClient.Generate),new[]{typeof(GenParams)});
        int sites=0;
        foreach(var op in instructions)
        {
            if(op.Calls(send)){op.opcode=OpCodes.Call; op.operand=AccessTools.Method(typeof(DialogueWait),"Utility");sites++;}
            yield return op;
        }
        if(sites!=1) throw new InvalidOperationException("Unrecognized utility model call count: "+sites);
    }
}

[HarmonyPatch(typeof(NeuralNPC),"GetNextMultiSpeaker")]
internal static class SpeakerFallbackPatch
{
    private static void Postfix(NeuralNPC? speaker, NeuralNPC toAsk, ref Task<NeuralNPC> __result)
    {
        // Preserve successful fast paths and other mods' already-complete selections.
        if (__result == null || __result.Status == TaskStatus.RanToCompletion) return;
        var box=DialogBox.Instance;
        if(box==null || !box.isOpen || box.endDialogQueued) return;
        var token=DialogueWait.Token;
        var group=NeuralNPC.multiDialogParticipants;
        __result=RecoveryPolicy.SelectOrFallback(__result,
            () => !token.IsCancellationRequested && box!=null && box==DialogBox.Instance && box.isOpen &&
                 !box.endDialogQueued && ReferenceEquals(group,NeuralNPC.multiDialogParticipants),
            () =>
            {
                // Native null means "player's turn" only AFTER an NPC spoke.
                // After player input the caller instead requires a real participant.
                Plugin.Log.LogWarning("Group speaker lookup unavailable; continuing locally without resubmitting input.");
                bool afterNpc = speaker!=null;
                var next=RecoveryPolicy.LocalSpeaker(afterNpc,group,toAsk,n=>n!=null);
                if(afterNpc || next!=null) return next!;
                DialogueWait.OfferLeave(box,"No group speaker is available. You can leave this conversation.");
                throw new TurnGone();
            });
    }
}

[HarmonyPatch]
internal static class PlayerGroupFailurePatch
{
    private static MethodBase TargetMethod() => Plugin.Body("OnMultiInputCallback");
    internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var set=AccessTools.Method(typeof(AsyncVoidMethodBuilder),nameof(AsyncVoidMethodBuilder.SetException));
        int sites=0;
        foreach(var op in instructions)
        {
            if(op.Calls(set)){op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(PlayerGroupFailurePatch),"Finish");sites++;}
            yield return op;
        }
        if(sites!=1) throw new InvalidOperationException("Unrecognized group input exception handler");
    }
    internal static void Finish(ref AsyncVoidMethodBuilder builder, Exception error)
    {
        if(error is TurnGone){builder.SetResult();return;}
        var scope = DialogueWait.Foreground.Value;
        var box=DialogBox.Instance;
        if(scope.HasValue && !scope.Value.IsCancellationRequested && box!=null && box.isOpen && !box.endDialogQueued)
        {
            Plugin.Log.LogWarning("Dialogue could not continue ("+error.GetType().Name+"); restoring Leave controls.");
            try { DialogueWait.OfferLeave(box,"This turn could not continue. You can leave this conversation."); }
            catch(Exception uiError){Plugin.Log.LogWarning("Could not restore dialogue controls: "+uiError.GetType().Name);}
        }
        builder.SetException(error); // preserve unexpected exception and diagnostics
    }
}

[HarmonyPatch(typeof(DialogBox),"Update")]
internal static class EscapePatch
{
    private static bool tracking, notified;
    private static float since;
    private static void Postfix(DialogBox __instance, GameObject ___spinner, bool ___isNPCDIalog)
    {
        if(!___isNPCDIalog || !__instance.isOpen || __instance.endDialogQueued || ___spinner==null ||
            !___spinner.activeInHierarchy || !DialogueWait.HasPendingSend || NeuralNPC.npcFunctionsBeingInvoked || RetryPanel.Waiting)
        {tracking=false;notified=false;return;}
        if(!tracking){tracking=true;since=Time.realtimeSinceStartup;}
        if(Input.GetKeyDown(KeyCode.Backspace) && (Input.GetKey(KeyCode.LeftControl)||Input.GetKey(KeyCode.RightControl)))
        {
            DialogueWait.OfferLeave(__instance,"Stopped waiting for the model. Choose Leave to return to the game.");
            tracking=false;notified=false;
        }
        else if(!notified && Time.realtimeSinceStartup-since>=12 && UpperNotificationUI.Instance!=null)
        {
            notified=true;
            UpperNotificationUI.Instance.OneOff("Waiting for dialogue. Ctrl+Backspace restores the Leave control.");
        }
    }
}
