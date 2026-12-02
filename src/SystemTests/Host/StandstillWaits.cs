using System;
using System.Threading.Tasks;

namespace SystemTests.Host;

/// <summary>Helpers for scenarios about whether a code waits for the machine to stop before it runs</summary>
internal static class StandstillWaits
{
    /// <summary>Long enough for a code that is not waiting to have finished many times over</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Send a code while an X move is held queued by a frozen timeline, then run the timeline until the code has answered
    /// </summary>
    /// <param name="bench">A bench stepped by <paramref name="timeline"/> whose machine has an X axis</param>
    /// <param name="timeline">The timeline the bench is stepped by</param>
    /// <param name="code">The code to send</param>
    /// <returns>Whether the code answered while the move was held, which a code that waits for standstill cannot, and its reply</returns>
    public static async Task<(bool AnsweredWhileMoving, string Reply)> RunWhileAMoveIsQueuedAsync(this Bench bench, SteppedTimeline timeline, string code)
    {
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X10 F600");

        Task<string> reply = bench.Host.ExecuteCodeAsync(code);
        await Task.Delay(Settle);
        bool answered = reply.IsCompleted;
        return (answered, await timeline.WhileRunningAsync(() => reply));
    }
}
