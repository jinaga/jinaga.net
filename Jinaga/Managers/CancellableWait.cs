using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Managers
{
    /// <summary>
    /// Lets one caller stop waiting for work that others may share. Cancelling the token ends
    /// the wait and leaves the work running.
    /// </summary>
    internal static class CancellableWait
    {
        /// <summary>
        /// Waits for the task, or throws <see cref="OperationCanceledException"/> as soon as
        /// the token is cancelled.
        /// </summary>
        public static async Task<T> OrCancelled<T>(this Task<T> task, CancellationToken cancellationToken)
        {
            if (!task.IsCompleted && cancellationToken.CanBeCanceled)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                {
                    await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
                }
                if (!task.IsCompleted)
                {
                    // Nobody may be left to see the task fail, so observe the failure here.
                    _ = task.ContinueWith(abandoned => _ = abandoned.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            return await task.ConfigureAwait(false);
        }
    }
}
