using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NLog;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Plugins;
using NzbDrone.Plugin.Tidal;
using TidalSharp;
using TidalSharp.Data;

namespace NzbDrone.Core.Download.Clients.Tidal.Queue
{
    public class DownloadItem
    {
        public static async Task<DownloadItem> From(RemoteAlbum remoteAlbum)
        {
            var url = remoteAlbum.Release.DownloadUrl.Trim();
            var quality = remoteAlbum.Release.Container switch
            {
                "96" => AudioQuality.LOW,
                "320" => AudioQuality.HIGH,
                "Lossless" => AudioQuality.LOSSLESS,
                "24bit Lossless" => AudioQuality.HI_RES_LOSSLESS,
                _ => AudioQuality.HIGH,
            };

            DownloadItem item = null;
            if (url.Contains("tidal", StringComparison.CurrentCultureIgnoreCase))
            {
                if (TidalURL.TryParse(url, out var tidalUrl))
                {
                    item = new()
                    {
                        ID = Guid.NewGuid().ToString(),
                        Status = DownloadItemStatus.Queued,
                        Bitrate = quality,
                        RemoteAlbum = remoteAlbum,
                        _tidalUrl = tidalUrl,
                    };

                    await item.SetTidalData();
                }
            }

            return item;
        }

        public static DownloadItem FromPersisted(PersistedDownloadItem persisted)
        {
            if (!TidalURL.TryParse(persisted.TidalUrl, out var tidalUrl))
                return null;

            if (!Enum.TryParse<AudioQuality>(persisted.Quality, out var quality))
                quality = AudioQuality.HIGH;

            if (!Enum.TryParse<DownloadItemStatus>(persisted.Status, out var status))
                status = DownloadItemStatus.Queued;

            // Build tracks array from persisted tracks
            (string id, int chunks)[] tracks = null;
            if (persisted.Tracks != null && persisted.Tracks.Length > 0)
            {
                tracks = persisted.Tracks.Select(t => (t.Id, t.Chunks)).ToArray();
            }

            JObject tidalAlbum = null;
            if (!string.IsNullOrEmpty(persisted.TidalAlbumJson))
            {
                try { tidalAlbum = JObject.Parse(persisted.TidalAlbumJson); }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"Failed to parse persisted Tidal album JSON for {persisted.Id}: {ex.Message}");
                }
            }

            return new DownloadItem
            {
                ID = persisted.Id,
                Title = persisted.Title,
                Artist = persisted.Artist,
                Explicit = persisted.Explicit,
                Bitrate = quality,
                Status = status,
                TotalSize = persisted.TotalSize,
                // An unfinished order starts over and sets its folder again. One saved by an older version
                // names a folder it may share, which Lidarr would delete if the order failed first
                DownloadFolder = status == DownloadItemStatus.Queued ? null : persisted.DownloadFolder,
                FailureMessage = persisted.FailureMessage,
                _tidalUrl = tidalUrl,
                _tidalAlbum = tidalAlbum,
                _tracks = tracks,
                _chunksTotal = tracks?.Sum(t => t.chunks) ?? 0,
                _chunksDownloaded = 0,
            };
        }

        public string ID { get; private set; }

        public string Title { get; private set; }
        public string Artist { get; private set; }
        public bool Explicit { get; private set; }

        public RemoteAlbum RemoteAlbum {  get; private set; }

        public string DownloadFolder { get; private set; }

        public AudioQuality Bitrate { get; private set; }
        public DownloadItemStatus Status { get; set; }

        // A retried track counts its chunks twice
        public float Progress { get => Math.Min(_chunksDownloaded / (float)Math.Max(_chunksTotal, 1), 1f); }
        public long DownloadedSize { get => (long)(Progress * TotalSize); }
        public long TotalSize { get; private set; }

        private int _chunksDownloaded;
        private int _chunksTotal;

        public string FailureMessage { get; private set; }

        /// <summary>
        /// Whether Lidarr is told about this item. A failure saved by a plugin version that hid failures
        /// has no message and stays hidden: reporting them all at once would blocklist and search again
        /// for every album that failed since the queue file was created.
        /// </summary>
        public bool IsReported => Status != DownloadItemStatus.Failed || FailureMessage != null;

        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

        private (string id, int chunks)[] _tracks;
        private TidalURL _tidalUrl;
        private JObject _tidalAlbum;

        internal TidalURL TidalUrlInfo => _tidalUrl;
        internal JObject TidalAlbum => _tidalAlbum;
        internal (string id, int chunks)[] Tracks => _tracks;

        public PersistedDownloadItem ToPersistedItem(string lidarrArtistName)
        {
            return new PersistedDownloadItem
            {
                Id = ID,
                TidalUrl = _tidalUrl?.Url,
                TidalId = _tidalUrl?.Id,
                Quality = Bitrate.ToString(),
                Status = Status == DownloadItemStatus.Downloading ? "Queued" : Status.ToString(),
                Title = Title,
                Artist = Artist,
                LidarrArtistName = lidarrArtistName,
                Explicit = Explicit,
                TotalSize = TotalSize,
                DownloadFolder = DownloadFolder,
                FailureMessage = FailureMessage,
                TidalAlbumJson = _tidalAlbum?.ToString(Newtonsoft.Json.Formatting.None),
                Tracks = _tracks?.Select(t => new PersistedTrack { Id = t.id, Chunks = t.chunks }).ToArray(),
            };
        }

        public Task DoDownload(TidalSettings settings, Logger logger, CancellationToken cancellation = default) => DownloadTracks(
            async (trackId, token) =>
            {
                await DoTrackDownload(trackId, settings, logger, token);
                if (settings.DownloadDelay)
                {
                    var delay = (float)Random.Shared.NextDouble() * (settings.DownloadDelayMax - settings.DownloadDelayMin) + settings.DownloadDelayMin;
                    await Task.Delay((int)(delay * 1000), token);
                }
            },
            (trackId, ex) =>
            {
                logger.Error("Error while downloading Tidal track " + trackId);
                logger.Error(ex.ToString());
            },
            RetryDelay,
            cancellation);

        internal async Task DownloadTracks(Func<string, CancellationToken, Task> download, Action<string, Exception> onError, TimeSpan retryDelay, CancellationToken cancellation = default)
        {
            // Two at a time (was three) to help prevent "Too many open files" errors
            var failed = await TrackDownloadRunner.RunAsync(_tracks.Select(t => t.id).ToList(), download, onError, 2, retryDelay, cancellation);

            if (failed.Count > 0)
                Fail($"{failed.Count} of {_tracks.Length} tracks could not be downloaded from Tidal in two tries (track IDs: {string.Join(", ", failed)})");
            else
                Status = DownloadItemStatus.Completed;
        }

        /// <summary>
        /// Every order has its own folder. Lidarr deletes the folder of a failed download, so two orders of
        /// one album must not share it; the start of the order's ID tells them apart.
        /// </summary>
        internal string TrackPath(string downloadPath, string ext, JObject page) => Path.Combine(
            downloadPath,
            $"{MetadataUtilities.GetFilledTemplate("%albumartist%/%album%", ext, page, _tidalAlbum)} [{ID.Split('-')[0]}]",
            MetadataUtilities.GetFilledTemplate("%volume% - %track% - %title%.%ext%", ext, page, _tidalAlbum));

        /// <summary>
        /// Marks the download failed. The message is what makes it visible to Lidarr: see <see cref="IsReported"/>.
        /// </summary>
        public void Fail(string message)
        {
            FailureMessage = message;
            Status = DownloadItemStatus.Failed;
        }

        private async Task DoTrackDownload(string track, TidalSettings settings, Logger logger, CancellationToken cancellation = default)
        {
            var page = await TidalAPI.Instance.Client.API.GetTrack(track, cancellation);
            var songTitle = API.CompleteTitleFromPage(page);
            var artistName = page["artist"]!["name"]!.ToString();
            var albumTitle = page["album"]!["title"]!.ToString();
            var duration = page["duration"]!.Value<int>();

            var ext = (await TidalAPI.Instance.Client.Downloader.GetExtensionForTrack(track, Bitrate)).TrimStart('.');
            var outPath = TrackPath(settings.DownloadPath, ext, page);
            var outDir = Path.GetDirectoryName(outPath)!;

            DownloadFolder = outDir;
            if (!Directory.Exists(outDir))
                Directory.CreateDirectory(outDir);

            await TidalAPI.Instance.Client.Downloader.WriteRawTrackToFile(track, Bitrate, outPath, (i) => _chunksDownloaded++, cancellation);
            outPath = HandleAudioConversion(outPath, settings);

            var (plainLyrics, syncLyrics) = (string.Empty, (string)null);
            try
            {
                (plainLyrics, syncLyrics) = await FetchLyrics(track, songTitle, artistName, albumTitle, duration, settings, cancellation);
            }
            catch (Exception ex) when (!cancellation.IsCancellationRequested)
            {
                // The audio is here; a lyrics service that is down must not fail the album
                logger.Warn(ex, "Could not fetch lyrics for Tidal track " + track);
            }

            await TidalAPI.Instance.Client.Downloader.ApplyMetadataToFile(track, outPath, MediaResolution.s640, plainLyrics, token: cancellation);

            if (syncLyrics != null)
                await CreateLrcFile(TrackPath(settings.DownloadPath, "lrc", page), syncLyrics);

            // TODO: this is currently a waste of resources, if this pr ever gets merged, it can be reenabled
            // https://github.com/Lidarr/Lidarr/pull/4370
            /* try
            {
                string artOut = Path.Combine(outDir, "folder.jpg");
                if (!File.Exists(artOut))
                {
                    byte[] bigArt = await TidalAPI.Instance.Client.Downloader.GetArtBytes(page["DATA"]!["ALB_PICTURE"]!.ToString(), 1024, cancellation);
                    await File.WriteAllBytesAsync(artOut, bigArt, cancellation);
                }
            }
            catch (UnavailableArtException) { } */
        }

        private static async Task<(string plainLyrics, string syncLyrics)> FetchLyrics(string track, string songTitle, string artistName, string albumTitle, int duration, TidalSettings settings, CancellationToken cancellation)
        {
            var plainLyrics = string.Empty;
            string syncLyrics = null;

            var lyrics = await TidalAPI.Instance.Client.Downloader.FetchLyricsFromTidal(track, cancellation);
            if (lyrics.HasValue)
            {
                plainLyrics = lyrics.Value.plainLyrics;

                if (settings.SaveSyncedLyrics)
                    syncLyrics = lyrics.Value.syncLyrics;
            }

            if (settings.UseLRCLIB && (string.IsNullOrWhiteSpace(plainLyrics) || (settings.SaveSyncedLyrics && !(syncLyrics?.Any() ?? false))))
            {
                lyrics = await TidalAPI.Instance.Client.Downloader.FetchLyricsFromLRCLIB("lrclib.net", songTitle, artistName, albumTitle, duration, cancellation);
                if (lyrics.HasValue)
                {
                    if (string.IsNullOrWhiteSpace(plainLyrics))
                        plainLyrics = lyrics.Value.plainLyrics;
                    if (settings.SaveSyncedLyrics && !(syncLyrics?.Any() ?? false))
                        syncLyrics = lyrics.Value.syncLyrics;
                }
            }

            return (plainLyrics, syncLyrics);
        }

        private string HandleAudioConversion(string filePath, TidalSettings settings)
        {
            if (!settings.ExtractFlac && !settings.ReEncodeAAC)
                return filePath;

            var codecs = FFMPEG.ProbeCodecs(filePath);
            if (codecs.Contains("flac") && settings.ExtractFlac)
            {
                var newFilePath = Path.ChangeExtension(filePath, "flac");
                try
                {
                    FFMPEG.ConvertWithoutReencode(filePath, newFilePath);
                    if (File.Exists(filePath))
                        File.Delete(filePath);
                    return newFilePath;
                }
                catch (FFMPEGException)
                {
                    if (File.Exists(newFilePath))
                        File.Delete(newFilePath);
                    return filePath;
                }
            }

            if (codecs.Contains("aac") && settings.ReEncodeAAC)
            {
                var newFilePath = Path.ChangeExtension(filePath, "mp3");
                try
                {
                    int bitrate;
                    using (var tagFile = TagLib.File.Create(filePath))
                    {
                        bitrate = tagFile.Properties.AudioBitrate;
                    }

                    FFMPEG.Reencode(filePath, newFilePath, bitrate);
                    if (File.Exists(filePath))
                        File.Delete(filePath);
                    return newFilePath;
                }
                catch (FFMPEGException)
                {
                    if (File.Exists(newFilePath))
                        File.Delete(newFilePath);
                    return filePath;
                }
            }

            return filePath;
        }

        private async Task SetTidalData(CancellationToken cancellation = default)
        {
            if (_tidalUrl.EntityType != EntityType.Album)
                throw new InvalidOperationException();

            var album = await TidalAPI.Instance.Client.API.GetAlbum(_tidalUrl.Id, cancellation);
            var albumTracks = await TidalAPI.Instance.Client.API.GetAlbumTracks(_tidalUrl.Id, cancellation);

            var tracksTasks = albumTracks["items"]!.Select(async t =>
            {
                var chunks = await TidalAPI.Instance.Client.Downloader.GetChunksInTrack(t["id"]!.ToString(), Bitrate, cancellation);
                return (t["id"]!.ToString(), chunks);
            }).ToArray();

            var tracks = await Task.WhenAll(tracksTasks);
            _tracks ??= tracks;

            _tidalAlbum = album;

            Title = album["title"]!.ToString();
            Artist = album["artist"]!["name"]!.ToString();
            Explicit = album["explicit"]!.Value<bool>();
            _chunksTotal = _tracks.Sum(t => t.chunks);

            // Estimate byte size from album duration and bitrate
            var duration = album["duration"]?.Value<long>() ?? 0;
            var bps = Bitrate switch
            {
                AudioQuality.HI_RES_LOSSLESS => 345600L,
                AudioQuality.LOSSLESS => 105840L,
                AudioQuality.HIGH => 40000L,
                AudioQuality.LOW => 12000L,
                _ => 40000L
            };
            TotalSize = duration * bps;
        }

        private static async Task CreateLrcFile(string lrcFilePath, string syncLyrics)
        {
            await File.WriteAllTextAsync(lrcFilePath, syncLyrics);
        }
    }
}
