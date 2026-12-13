using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine.Networking;

namespace DialogueReplyRetry;

// Optional observation of the installed endpoint's own error path; no hook on
// successful response contents and no hard reference to the NovelAI assembly.
internal static class TransportDiagnostics
{
    private sealed class Clock { internal readonly Stopwatch Watch=Stopwatch.StartNew(); }
    private static readonly ConditionalWeakTable<UnityWebRequest,Clock> times=new();
    internal static void Install(Harmony h)
    {
        var type=AccessTools.TypeByName("NovelAIEndpoint.NovelAIClient");
        if(type==null) return;
        try
        {
            var paced=AccessTools.Method(type,"SendPaced",new[]{typeof(UnityWebRequest)});
            var error=AccessTools.Method(type,"CreateException",new[]{typeof(UnityWebRequest)});
            if(paced==null || error==null) return;
            h.Patch(paced,prefix:new HarmonyMethod(typeof(TransportDiagnostics),"Begin"));
            h.Patch(error,prefix:new HarmonyMethod(typeof(TransportDiagnostics),"Failed"));
        }
        catch(Exception e){Plugin.Log.LogWarning("Optional NovelAI transport diagnostics unavailable: "+e.GetType().Name);}
    }
    private static void Begin(UnityWebRequest __0) => times.GetValue(__0,_=>new Clock());
    private static void Failed(UnityWebRequest __0)
    {
        try
        {
            var w=__0;
            string path=w.uri.AbsolutePath;
            string route=path.EndsWith("/chat/completions",StringComparison.Ordinal)?"chat":
                path.EndsWith("/completions",StringComparison.Ordinal)?"text":
                path.EndsWith("/models",StringComparison.Ordinal)?"models":"other";
            string duration=times.TryGetValue(w,out var clock)?clock.Watch.Elapsed.TotalSeconds.ToString("F1"):"unknown";
            Plugin.Log.LogWarning($"NovelAI transport: utc={DateTime.UtcNow:O}, route={route}, result={w.result}, status={w.responseCode}, " +
                $"received={w.downloadedBytes} bytes, elapsedIncludingPacing={duration}s, requestTimeout={w.timeout}s, category={Category(w.error)}.");
        }
        catch(Exception){ /* Diagnostics must not alter the original failure. */ }
    }
    internal static string Category(string? error)
    {
        string s=(error??"").ToLowerInvariant();
        if(s.Contains("timeout")||s.Contains("timed out"))return "timeout";
        if(s.Contains("tls")||s.Contains("ssl")||s.Contains("certificate"))return "TLS";
        if(s.Contains("resolve")||s.Contains("dns"))return "DNS";
        if(s.Contains("reset"))return "reset";
        if(s.Contains("read")||s.Contains("receiv"))return "read";
        if(s.Contains("connect"))return "connect";
        if(s.Contains("abort"))return "aborted";
        return "other";
    }
}
