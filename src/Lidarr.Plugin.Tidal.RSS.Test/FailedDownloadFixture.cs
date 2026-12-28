using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Clients.Tidal;
using NzbDrone.Core.Download.Clients.Tidal.Queue;

namespace Lidarr.Plugin.Tidal.RSS.Test
{
    [TestFixture]
    public class FailedDownloadFixture
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private TidalSettings _settings;
        private string QueueFile => Path.Combine(_settings.DownloadPath, ".tidal-queue.json");

        [SetUp]
        public void Setup()
        {
            _settings = new TidalSettings { DownloadPath = Directory.CreateTempSubdirectory("tidal-test").FullName };
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_settings.DownloadPath, true);

        private static PersistedDownloadItem Saved(string id, string status, string message = null, string[] tracks = null) => new()
        {
            Id = id,
            TidalUrl = "https://tidal.com/album/" + id,
            Quality = "LOSSLESS",
            Status = status,
            Title = "Album " + id,
            Artist = "Artist",
            FailureMessage = message,
            Tracks = tracks?.Select(t => new PersistedTrack { Id = t, Chunks = 1 }).ToArray(),
        };

        private TidalProxy GivenQueue(params PersistedDownloadItem[] items)
        {
            QueuePersistence.Save(items, QueueFile, Logger);
            return new TidalProxy(new CacheManager(), Logger);
        }

        [Test]
        public void should_report_a_new_failure_with_its_message()
        {
            var item = GivenQueue(Saved("1", "Failed", "2 of 9 tracks")).GetQueue(_settings).Single();

            Assert.That((item.DownloadId, item.Status, item.Message), Is.EqualTo(("1", DownloadItemStatus.Failed, "2 of 9 tracks")));
        }

        [Test]
        public void should_keep_a_failure_saved_by_an_older_version_hidden_and_saved()
        {
            var proxy = GivenQueue(Saved("1", "Failed"), Saved("2", "Completed"), Saved("3", "Completed"));

            Assert.That(proxy.GetQueue(_settings).Select(i => i.DownloadId), Is.EqualTo(new[] { "2", "3" }));
            proxy.RemoveFromQueue("3", _settings);
            Assert.That(QueuePersistence.Load(QueueFile, Logger).Select(i => i.Id), Is.EqualTo(new[] { "1", "2" }));
        }

        [Test]
        public void should_save_the_failure_message()
        {
            var item = DownloadItem.FromPersisted(Saved("1", "Queued"));
            item.Fail("why");

            var restored = DownloadItem.FromPersisted(item.ToPersistedItem("Artist"));

            Assert.That((restored.Status, restored.FailureMessage, restored.IsReported), Is.EqualTo((DownloadItemStatus.Failed, "why", true)));
        }

        [Test]
        public async Task should_fail_the_album_when_a_track_fails_twice()
        {
            var item = DownloadItem.FromPersisted(Saved("1", "Queued", tracks: ["t1", "t2"]));

            await item.DownloadTracks((id, _) => id == "t2" ? throw new InvalidOperationException() : Task.CompletedTask, (_, _) => { }, TimeSpan.Zero);

            Assert.That((item.Status, item.IsReported), Is.EqualTo((DownloadItemStatus.Failed, true)));
            Assert.That(item.FailureMessage, Does.StartWith("1 of 2 tracks").And.Contains("t2"));
        }

        [Test]
        public async Task should_complete_the_album_when_the_retry_works()
        {
            var item = DownloadItem.FromPersisted(Saved("1", "Queued", tracks: ["t1"]));
            var tries = 0;

            await item.DownloadTracks((_, _) => tries++ == 0 ? throw new InvalidOperationException() : Task.CompletedTask, (_, _) => { }, TimeSpan.Zero);

            Assert.That((item.Status, item.FailureMessage), Is.EqualTo((DownloadItemStatus.Completed, (string)null)));
        }

        [Test]
        public void should_report_a_download_that_stopped_with_an_error()
        {
            // Without a track list the download throws before the first track
            var proxy = GivenQueue(Saved("1", "Queued"));

            Assert.That(() => proxy.GetQueue(_settings).Single().Status, Is.EqualTo(DownloadItemStatus.Failed).After(5000, 20));
            Assert.That(proxy.GetQueue(_settings).Single().Message, Is.Not.Empty);
        }

        [Test]
        public void should_keep_two_orders_of_one_album_after_a_restart()
        {
            var again = Saved("2", "Completed");
            again.TidalUrl = Saved("1", "Failed").TidalUrl;

            Assert.That(GivenQueue(Saved("1", "Failed"), again).GetQueue(_settings).Single().DownloadId, Is.EqualTo("2"));
            Assert.That(QueuePersistence.Load(QueueFile, Logger), Has.Count.EqualTo(2));
        }

        [TestCase("Artist", "Album", "Song", "Artist/Album [3b2a3caa]/01 - 02 - Song.flac")]
        [TestCase("R.E.M.", "Favor (From: The Album)", "Who?", "R.E.M_/Favor (From_ The Album) [3b2a3caa]/01 - 02 - Who_.flac")]
        [TestCase("..", "a/b\\\\c*\\\"d\\\"", "<e>|f\\t ", "._/a_b_c__d_ [3b2a3caa]/01 - 02 - _e__f__.flac")]
        public void should_give_each_order_its_own_folder_with_names_a_share_can_show(string artist, string album, string song, string expected)
        {
            var saved = Saved("3b2a3caa-e630-41c6-b57c-d1ebe1ce6297", "Queued");
            saved.TidalAlbumJson = $$"""{"title":"{{album}}","artist":{"name":"{{artist}}"},"artists":[],"numberOfTracks":1,"numberOfVolumes":1}""";
            // By reflection: the built plugin carries its own copy of the JSON library, so its JObject is another type
            var trackPath = typeof(DownloadItem).GetMethod("TrackPath", BindingFlags.Instance | BindingFlags.NonPublic);
            var page = trackPath!.GetParameters()[2].ParameterType.GetMethod("Parse", new[] { typeof(string) })!
                .Invoke(null, new object[] { $$"""{"title":"{{song}}","artist":{"name":"Artist"},"artists":[],"trackNumber":2,"volumeNumber":1}""" });

            Assert.That(trackPath.Invoke(DownloadItem.FromPersisted(saved), new[] { "/data", "flac", page }), Is.EqualTo("/data/" + expected));
        }

        [TestCase("Queued", null)]
        [TestCase("Completed", "/data/Artist/Album")]
        public void should_forget_the_folder_of_an_unfinished_order_after_a_restart(string status, string expected)
        {
            var saved = Saved("1", status);
            saved.DownloadFolder = "/data/Artist/Album";

            Assert.That(DownloadItem.FromPersisted(saved).DownloadFolder, Is.EqualTo(expected));
        }
    }
}
