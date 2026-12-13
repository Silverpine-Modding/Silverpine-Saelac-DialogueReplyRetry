using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using System.Threading;
using System.Runtime.CompilerServices;
using DialogueReplyRetry;
using HarmonyLib;
using KoboldSharp;

internal static class Program
{
    private static int count;
    static void Check(bool yes, string what) { if (!yes) throw new Exception(what); count++; }
    static Task<string> Fail(Exception e) => Task.FromException<string>(e);
    sealed class HttpFailure : Exception
    {
        internal long ResponseCode { get; }
        internal HttpFailure(long status) { ResponseCode=status; }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<bool> ScopeProbe(Task signal)
    {
        var before=DialogueWait.Foreground.Value;
        await signal;
        return before.HasValue && before==DialogueWait.Foreground.Value;
    }
    static void RecoveryChecks()
    {
        foreach(var status in new[]{0,408,429,502,503,504})
            Check(RecoveryPolicy.Transient(new HttpFailure(status)),"Transient code "+status);
        foreach(var status in new[]{400,401,402,403,404,405})
            Check(!RecoveryPolicy.Transient(new HttpFailure(status)),"Permanent code "+status);
        Check(!RecoveryPolicy.Transient(new WaitExpired()),"Do not resend a potentially live request on local deadline");
        int sends=0, pauses=0, warnings=0, fallbacks=0;
        var gate=new TaskCompletionSource<bool>();
        Task<string> Try(Func<Task<string>> send) => RecoveryPolicy.Once(send,()=>true,()=>{pauses++;return gate.Task;},e=>warnings++);
        const string prompt="Conversation characters: Kay, Gareth. Who speaks next?";
        var requests=new List<string>();
        var next=RecoveryPolicy.SelectOrFallback(Try(()=>{
            requests.Add(prompt); return ++sends==1?Fail(new HttpFailure(0)):Task.FromResult("Kay");
        }),()=>true,()=>{fallbacks++;return "Gareth";});
        Check(!next.IsCompleted && sends==1 && warnings==1 && pauses==1,"Wait for cooldown, do not require user input");
        gate.SetResult(true);
        Check(next.Result=="Kay" && requests.SequenceEqual(new[]{prompt,prompt}) && fallbacks==0,"Second attempt succeeds on identical selection prompt");
        sends=pauses=warnings=0;
        next=RecoveryPolicy.SelectOrFallback(Try(()=>{sends++;return Fail(new HttpFailure(0));}),()=>true,()=>{fallbacks++;return "Gareth";});
        Check(next.Result=="Gareth" && sends==2 && pauses==1 && fallbacks==1,"Two read failures use a local speaker, never a third POST");
        sends=pauses=warnings=0;
        next=RecoveryPolicy.SelectOrFallback(Try(()=>{sends++;return Fail(new HttpFailure(401));}),()=>true,()=>{fallbacks++;return "Player";});
        Check(next.Result=="Player" && sends==1 && pauses==0 && warnings==0,"Permanent failure does not repeat a billable call");
        sends=0;bool current=true;
        Error<TurnGone>(RecoveryPolicy.Once(()=>{sends++;return Fail(new HttpFailure(0));},()=>current,()=>{current=false;return Task.CompletedTask;},_=>{}));
        Check(sends==1,"Closing during cooldown suppresses retry");
        var pending=new TaskCompletionSource<string>();
        Error<WaitExpired>(RecoveryPolicy.Bound(pending.Task,CancellationToken.None,20));
        pending.SetException(new Exception("late test failure")); Check(pending.Task.IsFaulted,"Observe late faults without resuming dialogue");
        var cancel=new CancellationTokenSource();pending=new TaskCompletionSource<string>();
        var waiting=RecoveryPolicy.Bound(pending.Task,cancel.Token,5000);
        cancel.Cancel(); Error<TurnGone>(waiting); pending.SetResult("late reply");
        Check(RecoveryPolicy.Bound(Task.FromResult("OK"),CancellationToken.None).Result=="OK","Successful request unaffected");
        Error<TurnGone>(RecoveryPolicy.SelectOrFallback(Fail(new HttpFailure(0)),()=>false,()=>throw new Exception("Stale fallback")));
        Check(TransportDiagnostics.Category("Unable to read data")=="read" && TransportDiagnostics.Category("user-specific unknown text")=="other","Classify transport errors without logging arbitrary contents");
        var roster=new[]{"gone","Kay","Gareth"};
        Check(RecoveryPolicy.LocalSpeaker(false,roster,"Gareth",n=>n!="gone")=="Gareth","Prefer active addressee after player's turn");
        Check(RecoveryPolicy.LocalSpeaker(false,roster,"Orson",n=>n!="gone")=="Kay","Never select an absent group member");
        Check(RecoveryPolicy.LocalSpeaker(true,roster,"Gareth",n=>true)==null,"Return control to player after NPC turn");
        Check(RecoveryPolicy.LocalSpeaker(false,roster,"Gareth",n=>false)==null,"Empty roster signals safe leave");
        var sent=new List<string>();int choices=0,auto=0;
        var manual=RetryLoop.RunWithRecovery(prompt,s=>{sent.Add(s);return sent.Count<4?Fail(new HttpFailure(0)):Task.FromResult("ok");},
            _=>{choices++;return Task.FromResult(true);},()=>true,()=>Task.CompletedTask,_=>auto++);
        Check(manual.Result=="ok" && choices==2 && auto==1 && sent.All(s=>s==prompt),"Only one automatic retry; each click sends once");
    }
    static void Error<T>(Task<string> t, Exception? same = null) where T : Exception
    {
        try { t.GetAwaiter().GetResult(); }
        catch (T e) { Check(same == null || ReferenceEquals(e,same),"Wrong original exception"); return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    static void Main(string[] args)
    {
        RecoveryChecks();
        const string prompt = "<api_user>Question + facts<api_assistant>Kay: * ";
        var fail = new Exception("Unable to read data");
        var sent = new List<string>();
        var votes = new List<TaskCompletionSource<bool>>();
        var original = RetryLoop.Run(prompt, s => {
            sent.Add(s); return sent.Count < 3 ? Fail(fail) : Task.FromResult("one NPC reply"); },
            ex => { Check(ReferenceEquals(fail,ex),"Lost error"); var v=new TaskCompletionSource<bool>(); votes.Add(v); return v.Task; }, () => true);
        Check(sent.Count == 1 && votes.Count == 1 && !original.IsCompleted,"No send while waiting for first click");
        votes[0].SetResult(true);
        Check(!votes[0].TrySetResult(true) && sent.Count == 2 && votes.Count == 2 && !original.IsCompleted,"One call per click; second failure offers choice again");
        votes[1].SetResult(true);
        Check(original.GetAwaiter().GetResult() == "one NPC reply" && sent.Count == 3 && sent.All(s => s == prompt),"Both retries return to original caller with exact prefix and trailing space");
        int asks=0;
        Check(RetryLoop.Run(prompt, s=>Task.FromResult(s), ex=>{asks++;return Task.FromResult(true);},()=>true).Result==prompt && asks==0,"Normal reply unchanged");
        Error<Exception>(RetryLoop.Run(prompt, s=>Fail(fail), ex=>Task.FromResult(false),()=>true),fail);
        int staleSends=0; bool current=true;
        Error<TurnGone>(RetryLoop.Run(prompt,s=>{staleSends++;return Fail(fail);},ex=>{current=false;return Task.FromResult(true);},()=>current));
        Check(staleSends==1,"Closing a suspended scene cannot replay the prompt");
        Error<TurnGone>(RetryLoop.Run(prompt,s=>Fail(fail),ex=>throw new Exception("Should not open stale UI"),()=>false));
        int calls=0; current=true;
        Error<TurnGone>(RetryLoop.Run(prompt,s=>{if (++calls==1) return Fail(fail); current=false;return Task.FromResult("late");}, ex=>Task.FromResult(true),()=>current));
        var canceled = new TaskCanceledException();
        Error<TaskCanceledException>(RetryLoop.Run(prompt,s=>Fail(canceled),ex=>Task.FromResult(false),()=>true),canceled);

        var target=Plugin.Body("Generate");
        var il=PatchProcessor.GetOriginalInstructions(target);
        var send=AccessTools.Method(typeof(KoboldClient),nameof(KoboldClient.Generate));
        int before=il.Count(i=>i.Calls(send));
        var rew=SendPatch.Transpiler(il).ToList();
        Check(before==2 && !rew.Any(i=>i.Calls(send)) && rew.Count(i=>i.Calls(AccessTools.Method(typeof(Plugin),"Generate")))==2,"Only two real dialogue generation sites wrapped");
        foreach(var name in new[]{"GenerateDialog","GenerateMultiDialog"})
        {
            var inst=PatchProcessor.GetOriginalInstructions(Plugin.Body(name),out ILGenerator gen);
            var guarded=AbandonedTurnPatch.Transpiler(inst,gen).ToList();
            Check(guarded.Count(i=>i.opcode==OpCodes.Isinst && Equals(i.operand,typeof(TurnGone)))==1,"Guard real "+name+" catch");
        }
        var assembly=typeof(Plugin).Assembly;
        Check(assembly.GetReferencedAssemblies().Any(x=>x.Name=="ModdingTools") && !assembly.GetReferencedAssemblies().Any(x=>x.Name=="NovelAIEndpoint"),"Standalone with shared Modding Tools UI");
        var h=new Harmony("test.silverpine.replyretrypatches"); try
        {
            h.PatchAll(assembly);
            var patched=h.GetPatchedMethods().ToArray();
            foreach (var name in new[]{"TriggerDialog","TriggerMultiDialog"})
            {
                var entry=AccessTools.Method(typeof(NeuralNPC),name);
                var body=Plugin.Body(name);
                Check(!patched.Contains(entry) && !patched.Contains(body),
                    name+": leave the native portrait initializer and its state machine untouched");
            }
            foreach (var name in new[]{"GenerateDialog","GenerateMultiDialog","OnMultiInputCallback"})
                Check(patched.Contains(AccessTools.Method(typeof(NeuralNPC),name)) && patched.Contains(Plugin.Body(name)),
                    name+": retain foreground recovery after portrait setup");
            Check(patched.Contains(AccessTools.Method(typeof(NeuralNPC),"GetNextMultiSpeaker")) && patched.Length==14,
                "Keep group selection fallback and all fourteen intended game targets");
            var provider = Assembly.LoadFrom(System.IO.Path.Combine(args[0],"BepInEx","plugins","NovelAIEndpoint.dll"));
            TransportDiagnostics.Install(h);
            Check(h.GetPatchedMethods().Count(m=>m.DeclaringType?.Assembly==provider)==2,"Both installed NovelAI diagnostic hooks applied");
            var providerException=provider.GetType("NovelAIEndpoint.NovelAIClient+NovelAIRequestException",true);
            Check(providerException.GetProperty("ResponseCode",BindingFlags.Instance|BindingFlags.NonPublic)?.PropertyType==typeof(long),"Transport status recognized on installed provider");
            var utility=AccessTools.Method(AccessTools.Method(typeof(InferenceServerSetupHandler),"GenerateLowTemp")
                .GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType,"MoveNext");
            Check(UtilitySendPatch.Transpiler(PatchProcessor.GetOriginalInstructions(utility)).Count(i=>
                i.Calls(AccessTools.Method(typeof(DialogueWait),"Utility")))==1,"Real utility send covered exactly once");
            Check(PlayerGroupFailurePatch.Transpiler(PatchProcessor.GetOriginalInstructions(Plugin.Body("OnMultiInputCallback")))
                .Count(i=>i.Calls(AccessTools.Method(typeof(PlayerGroupFailurePatch),"Finish")))==1,"Actual async-void group fault path guarded");
            h.Patch(AccessTools.Method(typeof(Program),"ScopeProbe"),
                prefix:new HarmonyMethod(typeof(ForegroundPatch),"Prefix"),finalizer:new HarmonyMethod(typeof(ForegroundPatch),"Finalizer"));
            var signal=new TaskCompletionSource<bool>();var probe=ScopeProbe(signal.Task);
            Check(!DialogueWait.Foreground.Value.HasValue && !probe.IsCompleted,"No foreground policy leaked to concurrent work");
            signal.SetResult(true);
            Check(probe.Result && !DialogueWait.Foreground.Value.HasValue,"Foreground scope flows across await under game Mono");
        } finally {h.UnpatchSelf();}
        Console.WriteLine($"Passed {count} manual retry and installed-game integration checks.");
    }
}
