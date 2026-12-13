using System;
using System.Threading.Tasks;

namespace DialogueReplyRetry;

// Only this private-to-the-plugin marker bypasses the game's normal error UI,
// and only when a suspended request no longer owns a conversation.
// Use a fault, not Task cancellation: Mono can replace an OperationCanceledException
// subtype with TaskCanceledException before the parent's catch sees our marker.
internal sealed class TurnGone : Exception { }

internal static class RetryLoop
{
    // Offer only one automatic retry for this turn. Each later manual choice
    // authorizes exactly one send, even if the endpoint is still unavailable.
    internal static Task<T> RunWithRecovery<T>(string prompt, Func<string, Task<T>> send,
        Func<Exception, Task<bool>> ask, Func<bool> current, Func<Task> pause, Action<Exception> report)
    {
        bool first = true;
        return Run(prompt, s => {
            if (!first) return send(s);
            first = false;
            return RecoveryPolicy.Once(() => send(s), current, pause, report);
        }, ask, current);
    }
    internal static async Task<T> Run<T>(string original, Func<string, Task<T>> send,
        Func<Exception, Task<bool>> ask, Func<bool> current)
    {
        bool hadFailure = false;
        while (true)
        {
            T reply;
            try { reply = await send(original); }
            catch (Exception ex) when (!(ex is TurnGone) && !(ex is OutOfMemoryException))
            {
                if (!current()) throw new TurnGone();
                hadFailure = true;
                bool again = await ask(ex);
                if (!current()) throw new TurnGone();
                if (!again) throw; // explicitly declined: normal game error/leave path
                continue;
            }
            if (hadFailure && !current()) throw new TurnGone();
            return reply;
        }
    }
}
