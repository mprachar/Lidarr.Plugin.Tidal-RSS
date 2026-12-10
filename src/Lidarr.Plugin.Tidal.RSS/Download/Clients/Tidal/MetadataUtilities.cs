using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using TidalSharp;

namespace NzbDrone.Core.Download.Clients.Tidal
{
    internal static class MetadataUtilities
    {
        public static string GetFilledTemplate(string template, string ext, JObject tidalPage, JObject tidalAlbum)
        {
            var rawReleaseDate = tidalAlbum["releaseDate"]?.ToString() ?? tidalAlbum["streamStartDate"]?.ToString();
            var releaseDate = !string.IsNullOrEmpty(rawReleaseDate) ? DateTime.Parse(rawReleaseDate, CultureInfo.InvariantCulture) : DateTime.MinValue;

            return GetFilledTemplate_Internal(template,
                API.CompleteTitleFromPage(tidalPage),
                API.CompleteTitleFromPage(tidalAlbum),
                tidalAlbum["artist"]!["name"]!.ToString(),
                tidalPage["artist"]!["name"]!.ToString(),
                tidalAlbum["artists"]!.Select(a => a["name"]!.ToString()).ToArray(),
                tidalPage!["artists"]!.Select(a => a["name"]!.ToString()).ToArray(),
                $"{(int)tidalPage["trackNumber"]!:00}",
                tidalAlbum["numberOfTracks"]!.ToString(),
                $"{(int)tidalPage["volumeNumber"]!:00}",
                tidalAlbum["numberOfVolumes"]!.ToString(),
                releaseDate.Year.ToString(CultureInfo.InvariantCulture),
                ext);
        }

        private static string GetFilledTemplate_Internal(string template, string title, string album, string albumArtist, string artist, string[] albumArtists, string[] artists, string track, string trackCount, string volume, string volumeCount, string year, string ext)
        {
            StringBuilder t = new(template);
            ReplaceC("%title%", title);
            ReplaceC("%album%", album);
            ReplaceC("%albumartist%", albumArtist);
            ReplaceC("%artist%", artist);
            ReplaceC("%albumartists%", string.Join("; ", albumArtists));
            ReplaceC("%artists%", string.Join("; ", artists));
            ReplaceC("%track%", track);
            ReplaceC("%trackcount%", trackCount);
            ReplaceC("%volume%", volume);
            ReplaceC("%volumecount%", volumeCount);
            ReplaceC("%ext%", ext);
            ReplaceC("%year%", year);

            return t.ToString();

            void ReplaceC(string o, string r)
            {
                t.Replace(o, CleanPath(r));
            }
        }

        // Windows' invalid file-name characters, used on every OS. On Linux, Path.GetInvalidFileNameChars()
        // is only '/' and '\0', so a title like "o\i" became a folder named "o\i", and Lidarr's OsPath then
        // read that '\' as a separator ("o/i") and found no files. The share may also be SMB.
        private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars()
            .Concat(new[] { '"', '<', '>', '|', ':', '*', '?', '\\', '/' })
            .Concat(Enumerable.Range(0, 32).Select(i => (char)i))
            .Distinct()
            .ToArray();

        public static string CleanPath(string str)
        {
            foreach (var c in InvalidFileNameChars)
            {
                str = str.Replace(c, '_');
            }

            return str;
        }
    }
}
