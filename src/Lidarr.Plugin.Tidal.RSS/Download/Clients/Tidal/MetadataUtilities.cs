using System;
using System.Globalization;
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

        /// <summary>
        /// Makes a value safe as a file or folder name, also over a network share: Samba shows a name that Windows
        /// does not allow under a generated short name, so the path Lidarr reports does not exist there. The list is
        /// written out because Path.GetInvalidFileNameChars() holds only '/' and NUL on Linux.
        /// </summary>
        public static string CleanPath(string str)
        {
            var clean = string.Concat(str.Select(c => c < ' ' || "\\/:*?\"<>|".Contains(c) ? '_' : c));
            return clean.EndsWith('.') || clean.EndsWith(' ') ? clean[..^1] + "_" : clean;
        }
    }
}
