using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NzbDrone.Core.Download.Clients.Tidal.Queue
{
    /// <summary>
    /// Downloads an album's tracks, then tries the ones that failed once more.
    /// </summary>
    internal static class TrackDownloadRunner
    {
        /// <returns>The tracks that failed both times, in the order given.</returns>
        public static async Task<IReadOnlyList<string>> RunAsync(
            IReadOnlyCollection<string> trackIds,
            Func<string, CancellationToken, Task> download,
            Action<string, Exception> onError,
            int concurrency,
            TimeSpan retryDelay,
            CancellationToken cancellation = default)
        {
            var failed = await RunOnceAsync(trackIds, download, onError, concurrency, cancellation);
            if (failed.Count == 0)
                return failed;

            await Task.Delay(retryDelay, cancellation);
            return await RunOnceAsync(failed, download, onError, concurrency, cancellation);
        }

        private static async Task<IReadOnlyList<string>> RunOnceAsync(
            IReadOnlyCollection<string> trackIds,
            Func<string, CancellationToken, Task> download,
            Action<string, Exception> onError,
            int concurrency,
            CancellationToken cancellation)
        {
            using SemaphoreSlim semaphore = new(concurrency, concurrency);

            var results = await Task.WhenAll(trackIds.Select(id => Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellation);
                try
                {
                    await download(id, cancellation);
                    return true;
                }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    // An HTTP timeout can arrive as a TaskCanceledException too. Only our own token means
                    // the download was removed; anything else is a track that did not arrive.
                    onError(id, ex);
                    return false;
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellation)));

            return trackIds.Where((_, i) => !results[i]).ToList();
        }
    }
}
