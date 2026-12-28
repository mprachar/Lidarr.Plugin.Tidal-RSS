using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using NzbDrone.Common.Http;
using TidalSharp;
using TidalSharp.Data;
using TidalSharp.Exceptions;

namespace Lidarr.Plugin.Tidal.RSS.Test
{
    [TestFixture]
    public class DownloaderFixture
    {
        public class FakeHttp : DispatchProxy
        {
            public Func<HttpRequest, HttpResponse> Answer { get; set; }

            protected override object Invoke(MethodInfo method, object[] args) => method.Name == nameof(IHttpClient.ExecuteAsync)
                ? Task.FromResult(Answer((HttpRequest)args[0]))
                : throw new NotSupportedException(method.Name);
        }

        private readonly List<string> _parts = new();
        private int _manifests;
        private Downloader _downloader;

        // Each manifest names its own stream links, as Tidal's expire
        private void GivenTrack(string timeline, int badPart = -1)
        {
            _parts.Clear();
            _manifests = 0;
            var http = DispatchProxy.Create<IHttpClient, FakeHttp>();
            ((FakeHttp)http).Answer = request =>
            {
                var url = request.Url.FullUri;
                if (url.Contains("playbackinfo"))
                {
                    var mpd = $"""<MPD mediaPresentationDuration="PT8S"><Period><AdaptationSet contentType="audio" mimeType="audio/mp4"><Representation bandwidth="1" codecs="flac" audioSamplingRate="44100"><SegmentTemplate timescale="44100" initialization="https://cdn.test/{++_manifests}/0.mp4" media="https://cdn.test/{_manifests}/$Number$.mp4"><SegmentTimeline>{timeline}</SegmentTimeline></SegmentTemplate></Representation></AdaptationSet></Period></MPD>""";
                    var answer = new JObject { ["manifestMimeType"] = "application/dash+xml", ["manifest"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(mpd)) };
                    return new HttpResponse(request, new HttpHeader(), answer.ToString());
                }

                _parts.Add(url.Replace("https://cdn.test/", ""));
                var bad = Path.GetFileNameWithoutExtension(url) == badPart.ToString();
                return new HttpResponse(request, new HttpHeader(), "x", bad ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
            };
            var session = new Session(http);
            _downloader = new Downloader(http, new API(http, session), session);
        }

        private Task<DownloadData<byte[]>> Download() => _downloader.GetRawTrackBytes("1", AudioQuality.LOSSLESS);

        [TestCase("<S d='1'/>", 2)]
        [TestCase("<S d='1'/><S d='1'/>", 3)]
        [TestCase("<S d='1' r='3'/><S d='1'/>", 6)]
        [TestCase("<S d='1' r='3'/>", 5)]
        public async Task should_fetch_the_first_part_and_every_segment(string timeline, int parts)
        {
            GivenTrack(timeline);

            Assert.That((await Download()).Data, Has.Length.EqualTo(parts));
            Assert.That(_parts, Is.EqualTo(Enumerable.Range(0, parts).Select(i => $"1/{i}.mp4")));
        }

        [Test]
        public void should_fail_the_track_when_a_part_returns_an_error()
        {
            GivenTrack("<S d='1'/><S d='1'/>", badPart: 1);

            Assert.That(Download, Throws.InstanceOf<APIException>().With.Message.Contains("HTTP 403").And.Message.Not.Contains("cdn.test"));
        }

        [Test]
        public async Task should_fetch_new_links_for_every_try()
        {
            GivenTrack("<S d='1'/>");

            await Download();
            await Download();

            Assert.That(_parts, Is.EqualTo(new[] { "1/0.mp4", "1/1.mp4", "2/0.mp4", "2/1.mp4" }));
        }
    }
}
