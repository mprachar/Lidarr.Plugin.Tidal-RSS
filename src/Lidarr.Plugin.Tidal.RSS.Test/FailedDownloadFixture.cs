using System;
using System.IO;
using System.Linq;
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

        private static PersistedDownloadItem Saved(string id, string status, string message = null, string folder = null) => new()
        {
            Id = id,
            TidalUrl = "https://tidal.com/album/" + id,
            Quality = "LOSSLESS",
            Status = status,
            Title = "Album " + id,
            Artist = "Artist",
            FailureMessage = message,
            DownloadFolder = folder,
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

        [TestCase("Completed", "/x/Artist/Album", true)]
        [TestCase("Failed", "/x/Artist/Album", false)]
        [TestCase("Completed", "/x/Artist/Other", false)]
        public void should_know_when_another_live_download_uses_the_folder(string status, string folder, bool shared)
        {
            var proxy = GivenQueue(Saved("1", "Failed", "why", "/x/Artist/Album"), Saved("2", status, null, folder));

            Assert.That(proxy.SharesFolder("1", _settings), Is.EqualTo(shared));
        }

        [Test]
        public void should_not_call_an_unknown_or_folderless_download_shared()
        {
            var proxy = GivenQueue(Saved("1", "Failed", "why"), Saved("2", "Completed"));

            Assert.That((proxy.SharesFolder("1", _settings), proxy.SharesFolder("nope", _settings)), Is.EqualTo((false, false)));
        }
    }
}
