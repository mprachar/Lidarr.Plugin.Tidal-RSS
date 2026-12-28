using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using NzbDrone.Core.Download.Clients.Tidal.Queue;

namespace Lidarr.Plugin.Tidal.RSS.Test
{
    [TestFixture]
    public class TrackDownloadRunnerFixture
    {
        private readonly ConcurrentDictionary<string, int> _tries = new();
        private int _errors;

        [SetUp]
        public void Setup()
        {
            _tries.Clear();
            _errors = 0;
        }

        private async Task<string[]> Run(Func<string, int, Task> track, CancellationToken token = default)
        {
            var failed = await TrackDownloadRunner.RunAsync(
                new[] { "a", "b", "c" },
                (id, _) => track(id, _tries.AddOrUpdate(id, 1, (_, n) => n + 1)),
                (_, _) => Interlocked.Increment(ref _errors),
                2,
                TimeSpan.Zero,
                token);
            return failed.ToArray();
        }

        [Test]
        public async Task should_download_each_track_once_when_nothing_fails()
        {
            Assert.That(await Run((_, _) => Task.CompletedTask), Is.Empty);
            Assert.That(_tries.Values, Is.All.EqualTo(1));
        }

        [Test]
        public async Task should_retry_only_the_failed_track_and_succeed()
        {
            Assert.That(await Run((id, n) => id == "b" && n == 1 ? throw new InvalidOperationException() : Task.CompletedTask), Is.Empty);
            Assert.That((_tries["a"], _tries["b"], _tries["c"]), Is.EqualTo((1, 2, 1)));
        }

        [Test]
        public async Task should_name_the_tracks_that_fail_twice()
        {
            Assert.That(await Run((id, _) => id != "a" ? throw new InvalidOperationException() : Task.CompletedTask), Is.EqualTo(new[] { "b", "c" }));
            Assert.That(_tries["b"], Is.EqualTo(2));
        }

        [Test]
        public async Task should_count_an_http_timeout_as_a_failed_track()
        {
            Assert.That(await Run((id, _) => id == "c" ? throw new TaskCanceledException("HttpClient.Timeout") : Task.CompletedTask), Is.EqualTo(new[] { "c" }));
        }

        [Test]
        public void should_stop_without_a_retry_when_the_download_is_removed()
        {
            using var source = new CancellationTokenSource();

            Assert.CatchAsync<OperationCanceledException>(() => Run(
                (_, _) =>
                {
                    source.Cancel();
                    throw new OperationCanceledException();
                },
                source.Token));
            Assert.That(_tries.Values, Is.All.EqualTo(1));
            Assert.That(_errors, Is.Zero);
        }
    }
}
