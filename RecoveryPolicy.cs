using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace DialogueReplyRetry;

// A local wait expired, not a confirmed terminal transport failure: do not
// automatically send another paid POST while the previous one could be running.
internal sealed class WaitExpired : TimeoutException
{
    internal WaitExpired() : base("The model did not finish within the dialogue wait limit.") { }
}

internal static class RecoveryPolicy
{
    internal static bool Transient(Exception ex)
    {
        if (ex is WaitExpired || ex is TurnGone) return false;
        var prop = ex.GetType().GetProperty("ResponseCode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? ex.GetType().GetProperty("StatusCode");
        if (prop != null && prop.GetIndexParameters().Length == 0)
        {
            var value = prop.GetValue(ex);
            if (value is long || value is int || value is HttpStatusCode)
            {
                long code = Convert.ToInt64(value);
                return code <= 0 || code == 408 || code == 429 || (code >= 500 && code <= 599);
            }
        }
        if (ex is WebException web)
            return web.Status == WebExceptionStatus.Timeout || web.Status == WebExceptionStatus.ConnectionClosed ||
                web.Status == WebExceptionStatus.ConnectFailure || web.Status == WebExceptionStatus.ReceiveFailure ||
                web.Status == WebExceptionStatus.SendFailure || web.Status == WebExceptionStatus.NameResolutionFailure;
        if (ex is TimeoutException || ex is TaskCanceledException || ex is System.Net.Sockets.SocketException) return true;
        string s = ex.Message.ToLowerInvariant();
        return s.Contains("unable to read data") || s.Contains("connection reset") || s.Contains("connection refused") ||
            s.Contains("timed out") || s.Contains("could not resolve host") || (ex.InnerException != null && Transient(ex.InnerException));
    }

    internal static async Task<T> Once<T>(Func<Task<T>> send, Func<bool> current, Func<Task> pause, Action<Exception> report)
    {
        if (!current()) throw new TurnGone();
        T value;
        try { value = await send(); }
        catch (Exception ex) when (Transient(ex))
        {
            if (!current()) throw new TurnGone();
            report(ex);
            await pause();
            if (!current()) throw new TurnGone();
            value = await send();
        }
        if (!current()) throw new TurnGone();
        return value;
    }

    internal static async Task<T> Bound<T>(Task<T> pending, CancellationToken closed, int milliseconds = 90000)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(closed);
        try
        {
            if (!pending.IsCompleted && await Task.WhenAny(pending, Task.Delay(milliseconds, timer.Token)) != pending)
            {
                // The transport may not be cancellable. Never deliver its late
                // output to the game; observe any late exception without Unity APIs.
                _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (closed.IsCancellationRequested) throw new TurnGone();
                throw new WaitExpired();
            }
            T result = await pending;
            if (closed.IsCancellationRequested) throw new TurnGone();
            return result;
        }
        catch (Exception e) when (!(e is TurnGone) && !(e is OutOfMemoryException) && closed.IsCancellationRequested)
        { throw new TurnGone(); }
        finally { timer.Cancel(); }
    }

    internal static async Task<T> SelectOrFallback<T>(Task<T> original, Func<bool> current, Func<T> fallback)
    {
        try
        {
            var result = await original;
            if (!current()) throw new TurnGone();
            return result;
        }
        catch (Exception e) when (!(e is TurnGone) && !(e is OutOfMemoryException))
        {
            if (!current()) throw new TurnGone();
            return fallback();
        }
    }

    internal static T? LocalSpeaker<T>(bool afterNpc, IEnumerable<T>? group, T preferred, Func<T,bool> available) where T:class
    {
        if (afterNpc || group == null) return null;
        T? first = null;
        foreach (T member in group)
        {
            if (!available(member)) continue;
            if (EqualityComparer<T>.Default.Equals(member,preferred)) return member;
            first ??= member;
        }
        return first;
    }
}
