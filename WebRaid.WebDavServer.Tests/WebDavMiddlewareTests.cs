using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Test.Extensions.Logging;
using WebRaid.Abstraction.Speicher;
using WebRaid.Node.Raid;
using WebRaid.VDS;

namespace WebRaid.WebDavServer.Tests
{
    public class WebDavMiddlewareTests : BasisTestKlasse
    {
        private static readonly XNamespace Dav = "DAV:";
        private static readonly byte[] Schluessel = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

        private TestServer server;
        private HttpClient client;
        private RaidDateisystem fs;
        private IPAddress absender;

        public WebDavMiddlewareTests() : base(LogLevel.Debug) { }

        [SetUp]
        public void SetUp()
        {
            var knoten = Enumerable.Range(1, 3).Select(i => new TestKnoten($"K{i}")).ToArray();
            var raid = new RaidNode("Raid", knoten, new RaidOptionen { SegmentGroesse = 64 }, new FesterSchluessel(Schluessel), Lf.Logger<RaidNode>());
            fs = new RaidDateisystem(raid, Lf.Logger<RaidDateisystem>());
            absender = IPAddress.Loopback;

            server = new TestServer(new WebHostBuilder()
                .ConfigureServices(s => s.AddSingleton(fs).AddSingleton(Lf.Logger<WebDavMiddleware>()))
                .Configure(app =>
                {
                    app.Use((context, weiter) =>
                    {
                        context.Connection.RemoteIpAddress = absender;
                        return weiter(context);
                    });
                    app.UseWebRaidWebDav();
                }));
            client = server.CreateClient();
        }

        [TearDown]
        public void TearDown()
        {
            client.Dispose();
            server.Dispose();
        }

        private Task<HttpResponseMessage> Senden(string methode, string pfad, string inhalt = null, params (string Name, string Wert)[] koepfe)
        {
            var anfrage = new HttpRequestMessage(new HttpMethod(methode), pfad);
            if (inhalt != null) anfrage.Content = new StringContent(inhalt, Encoding.UTF8);
            foreach (var (name, wert) in koepfe) anfrage.Headers.TryAddWithoutValidation(name, wert);
            return client.SendAsync(anfrage);
        }

        private async Task<XDocument> Propfind(string pfad, string tiefe = "1")
        {
            var antwort = await Senden("PROPFIND", pfad, null, ("Depth", tiefe));
            antwort.StatusCode.Should().Be((HttpStatusCode)207);
            return XDocument.Parse(await antwort.Content.ReadAsStringAsync());
        }

        [Test]
        public async Task Options_MeldetWebDavKlasse2()
        {
            var antwort = await Senden("OPTIONS", "/");

            antwort.StatusCode.Should().Be(HttpStatusCode.OK);
            antwort.Headers.GetValues("DAV").Single().Should().Contain("2");
            antwort.Headers.GetValues("MS-Author-Via").Single().Should().Be("DAV");
        }

        [Test]
        public async Task Put_DannGet()
        {
            (await Senden("PUT", "/hallo.txt", "Hallo Welt")).StatusCode.Should().Be(HttpStatusCode.Created);
            (await Senden("PUT", "/hallo.txt", "Hallo Familie")).StatusCode.Should().Be(HttpStatusCode.NoContent);

            var antwort = await client.GetAsync("/hallo.txt");

            antwort.StatusCode.Should().Be(HttpStatusCode.OK);
            (await antwort.Content.ReadAsStringAsync()).Should().Be("Hallo Familie");
            antwort.Content.Headers.ContentType.MediaType.Should().Be("text/plain");
            antwort.Headers.ETag.Should().NotBeNull();
        }

        [Test]
        public async Task Get_Bereich()
        {
            var inhalt = string.Concat(Enumerable.Range(0, 100).Select(i => (char)('a' + i % 26)));
            await Senden("PUT", "/abc.bin", inhalt);

            var anfrage = new HttpRequestMessage(HttpMethod.Get, "/abc.bin");
            anfrage.Headers.Range = new RangeHeaderValue(70, 79);
            var antwort = await client.SendAsync(anfrage);

            antwort.StatusCode.Should().Be(HttpStatusCode.PartialContent);
            (await antwort.Content.ReadAsStringAsync()).Should().Be(inhalt.Substring(70, 10));
            antwort.Content.Headers.ContentRange.ToString().Should().Be("bytes 70-79/100");
        }

        [Test]
        public async Task Get_BereichAusserhalb_416()
        {
            await Senden("PUT", "/a", "123");
            var anfrage = new HttpRequestMessage(HttpMethod.Get, "/a");
            anfrage.Headers.Range = new RangeHeaderValue(10, 20);

            (await client.SendAsync(anfrage)).StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        }

        [Test]
        public async Task Head_OhneInhalt()
        {
            await Senden("PUT", "/a", "12345");

            var antwort = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/a"));

            antwort.StatusCode.Should().Be(HttpStatusCode.OK);
            antwort.Content.Headers.ContentLength.Should().Be(5);
        }

        [Test]
        public async Task Get_Fehlt_404()
        {
            (await client.GetAsync("/fehlt")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Test]
        public async Task Mkcol_UndPropfind()
        {
            (await Senden("MKCOL", "/Fotos")).StatusCode.Should().Be(HttpStatusCode.Created);
            (await Senden("MKCOL", "/Fotos")).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
            (await Senden("MKCOL", "/fehlt/unter")).StatusCode.Should().Be(HttpStatusCode.Conflict);
            await Senden("PUT", "/Fotos/Strand Bild.jpg", "jpg");

            var doc = await Propfind("/Fotos/");

            var antworten = doc.Descendants(Dav + "response").ToList();
            antworten.Should().HaveCount(2);
            antworten[0].Element(Dav + "href").Value.Should().Be("/Fotos/");
            antworten[0].Descendants(Dav + "collection").Should().ContainSingle();
            antworten[1].Element(Dav + "href").Value.Should().Be("/Fotos/Strand%20Bild.jpg");
            antworten[1].Descendants(Dav + "getcontentlength").Single().Value.Should().Be("3");
            antworten[1].Descendants(Dav + "getcontenttype").Single().Value.Should().Be("image/jpeg");
        }

        [Test]
        public async Task Propfind_Tiefe0_NurDerEintrag()
        {
            await Senden("PUT", "/a", "1");

            var doc = await Propfind("/", "0");

            doc.Descendants(Dav + "response").Should().ContainSingle();
        }

        [Test]
        public async Task Propfind_Fehlt_404_UndUnendlich_403()
        {
            (await Senden("PROPFIND", "/fehlt", null, ("Depth", "1"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Senden("PROPFIND", "/", null, ("Depth", "infinity"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [Test]
        public async Task Put_OhneElternordner_409()
        {
            (await Senden("PUT", "/fehlt/datei", "x")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        [Test]
        public async Task Delete_DateiUndOrdner()
        {
            await Senden("MKCOL", "/o");
            await Senden("PUT", "/o/a", "a");

            (await Senden("DELETE", "/o")).StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await Senden("DELETE", "/o")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Senden("DELETE", "/")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await fs.Auflisten("/")).Should().BeEmpty();
        }

        [Test]
        public async Task Move_Umbenennen()
        {
            await Senden("PUT", "/alt.txt", "inhalt");

            var antwort = await Senden("MOVE", "/alt.txt", null, ("Destination", "http://localhost/neu%20name.txt"));

            antwort.StatusCode.Should().Be(HttpStatusCode.Created);
            (await client.GetStringAsync("/neu%20name.txt")).Should().Be("inhalt");
            (await client.GetAsync("/alt.txt")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Test]
        public async Task Move_ZielVorhanden_UeberschreibenOderNicht()
        {
            await Senden("PUT", "/a", "a");
            await Senden("PUT", "/b", "b");

            (await Senden("MOVE", "/a", null, ("Destination", "http://localhost/b"), ("Overwrite", "F"))).StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
            (await Senden("MOVE", "/a", null, ("Destination", "http://localhost/b"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

            (await client.GetStringAsync("/b")).Should().Be("a");
        }

        [Test]
        public async Task Move_NurSchreibweise()
        {
            await Senden("PUT", "/datei.txt", "x");

            (await Senden("MOVE", "/datei.txt", null, ("Destination", "http://localhost/Datei.txt"))).StatusCode.Should().Be(HttpStatusCode.Created);

            (await fs.Auflisten("/")).Single().Name.Should().Be("Datei.txt");
        }

        [Test]
        public async Task Copy_OrdnerRekursiv()
        {
            await Senden("MKCOL", "/q");
            await Senden("MKCOL", "/q/u");
            await Senden("PUT", "/q/u/x", "x");

            (await Senden("COPY", "/q", null, ("Destination", "http://localhost/z"))).StatusCode.Should().Be(HttpStatusCode.Created);

            (await client.GetStringAsync("/z/u/x")).Should().Be("x");
            (await client.GetStringAsync("/q/u/x")).Should().Be("x");
        }

        [Test]
        public async Task Lock_UndUnlock_WieWindowsEsBraucht()
        {
            var lockBody = "<?xml version=\"1.0\"?><D:lockinfo xmlns:D=\"DAV:\"><D:lockscope><D:exclusive/></D:lockscope><D:locktype><D:write/></D:locktype></D:lockinfo>";

            var antwort = await Senden("LOCK", "/neu.docx", lockBody, ("Timeout", "Second-3600"));

            antwort.StatusCode.Should().Be(HttpStatusCode.Created, "Sperren einer freien Adresse legt eine leere Datei an");
            var token = antwort.Headers.GetValues("Lock-Token").Single();
            token.Should().StartWith("<opaquelocktoken:");
            XDocument.Parse(await antwort.Content.ReadAsStringAsync()).Descendants(Dav + "locktoken").Should().ContainSingle();
            (await fs.Info("/neu.docx")).Should().NotBeNull();
            (await Senden("UNLOCK", "/neu.docx", null, ("Lock-Token", token))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        [Test]
        public async Task Proppatch_BestaetigtZeitstempel()
        {
            await Senden("PUT", "/a", "a");
            var body = "<?xml version=\"1.0\"?><D:propertyupdate xmlns:D=\"DAV:\" xmlns:Z=\"urn:schemas-microsoft-com:\"><D:set><D:prop><Z:Win32LastModifiedTime>Sun, 29 Nov 2026 20:00:00 GMT</Z:Win32LastModifiedTime></D:prop></D:set></D:propertyupdate>";

            var antwort = await Senden("PROPPATCH", "/a", body);

            antwort.StatusCode.Should().Be((HttpStatusCode)207);
            var doc = XDocument.Parse(await antwort.Content.ReadAsStringAsync());
            doc.Descendants((XNamespace)"urn:schemas-microsoft-com:" + "Win32LastModifiedTime").Should().ContainSingle();
            doc.Descendants(Dav + "status").Single().Value.Should().Contain("200");
        }

        [Test]
        public async Task Get_Ordner_ZeigtListe()
        {
            await Senden("PUT", "/<b>.txt", "x");

            var html = await client.GetStringAsync("/");

            html.Should().Contain("&lt;b&gt;.txt").And.NotContain("<b>.txt");
        }

        [Test]
        public async Task NichtLokal_Abgewiesen()
        {
            absender = IPAddress.Parse("192.168.1.20");

            (await client.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [TestCase("attacker.example:8765")]
        [TestCase("192.168.1.5:8765")]
        public async Task FremderHostname_Abgewiesen(string host)
        {
            // DNS-Rebinding: die Verbindung kommt von 127.0.0.1, der Browser schickt aber den Namen der fremden Seite
            var antwort = await Senden("PROPFIND", "/", null, ("Host", host), ("Depth", "1"));

            antwort.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [TestCase("localhost")]
        [TestCase("localhost:8765")]
        [TestCase("127.0.0.1:8765")]
        [TestCase("[::1]:8765")]
        public async Task LokalerHostname_Angenommen(string host)
        {
            var antwort = await Senden("OPTIONS", "/", null, ("Host", host));

            antwort.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public async Task FremderOrigin_Abgewiesen()
        {
            var antwort = await Senden("GET", "/", null, ("Origin", "http://attacker.example"));

            antwort.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [Test]
        public async Task LokalerOrigin_Angenommen()
        {
            var antwort = await Senden("OPTIONS", "/", null, ("Origin", "http://127.0.0.1:8765"));

            antwort.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public void Bereinigt_EntferntZeilenumbrueche()
        {
            WebDavMiddleware.Bereinigt("/a\r\nGefälscht").Should().Be("/a__Gefälscht");
        }

        [Test]
        public async Task GrosseDatei_HinUndZurueck()
        {
            var daten = new byte[300_000];
            new Random(3).NextBytes(daten);

            (await client.PutAsync("/gross.bin", new ByteArrayContent(daten))).StatusCode.Should().Be(HttpStatusCode.Created);

            (await client.GetByteArrayAsync("/gross.bin")).Should().Equal(daten);
        }

        [TestCase("bytes=0-9", 100, 0, 9, true)]
        [TestCase("bytes=90-", 100, 90, 99, true)]
        [TestCase("bytes=-10", 100, 90, 99, true)]
        [TestCase("bytes=50-500", 100, 50, 99, true)]
        [TestCase("", 100, 0, 99, false)]
        [TestCase("bytes=0-1,5-6", 100, 0, 99, false)]
        public void Bereich_Auswerten(string kopf, long laenge, long von, long bis, bool teil)
        {
            WebDavMiddleware.Bereich(kopf, laenge).Should().Be((von, bis, teil));
        }

        [TestCase("bytes=100-", 100)]
        [TestCase("bytes=5-2", 100)]
        public void Bereich_Unerfuellbar(string kopf, long laenge)
        {
            WebDavMiddleware.Bereich(kopf, laenge).Should().BeNull();
        }

        private sealed class TestKnoten : IRawNode
        {
            private readonly ConcurrentDictionary<string, byte[]> inhalt = new ConcurrentDictionary<string, byte[]>();

            public TestKnoten(string name) => Name = name;

            public string Name { get; }

            public Task<Stream> Get(string adresse) =>
                Task.FromResult<Stream>(inhalt.TryGetValue(adresse, out var daten) ? new MemoryStream(daten, false) : null);

            public async Task<bool> Write(string adresse, Stream input)
            {
                using var kopie = new MemoryStream();
                await input.CopyToAsync(kopie);
                inhalt[adresse] = kopie.ToArray();
                return true;
            }

            public Task<bool> Del(string adresse) => Task.FromResult(inhalt.TryRemove(adresse, out _));
        }
    }
}
