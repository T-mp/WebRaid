using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using WebRaid.Node.Raid;
using WebRaid.WebDavServer;

namespace WebRaid.Verwaltung.Tests
{
    public class VerwaltungTests
    {
        private const string Lokal = "http://localhost";
        private string ordner;
        private TestServer server;
        private HttpClient client;
        private IPAddress absender;
        private RaidHalter halter;
        private Dictionary<string, string> werte;

        [SetUp]
        public void SetUp()
        {
            ordner = Path.Combine(Path.GetTempPath(), "webraid-verwaltung-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(ordner);
            File.WriteAllText(Path.Combine(ordner, "passphrase"), "test-passphrase");
            absender = IPAddress.Loopback;
            werte = new Dictionary<string, string>
            {
                ["Einstellungen"] = Path.Combine(ordner, "einstellungen.json"),
                ["RaidNode:Datenordner"] = Path.Combine(ordner, "daten"),
                ["RaidNode:Schutz"] = "passphrase",
                ["RaidNode:PassphraseDatei"] = Path.Combine(ordner, "passphrase"),
                ["RaidNode:CacheMB"] = "0"
            };
            Starten();
        }

        private void Starten()
        {
            client?.Dispose();
            server?.Dispose();
            var konfiguration = new ConfigurationBuilder().AddInMemoryCollection(werte).Build();
            server = new TestServer(new WebHostBuilder()
                .ConfigureServices(s => s.AddLogging().AddSingleton<IConfiguration>(konfiguration).AddWebRaidVerwaltung(konfiguration))
                .Configure(app =>
                {
                    app.Use((context, weiter) =>
                    {
                        context.Connection.RemoteIpAddress = absender;
                        return weiter(context);
                    });
                    app.UseWebRaidVerwaltung();
                    app.UseWebRaidWebDav();
                }));
            client = server.CreateClient();
            halter = server.Services.GetRequiredService<RaidHalter>();
        }

        [TearDown]
        public void TearDown()
        {
            client.Dispose();
            server.Dispose();
            Directory.Delete(ordner, true);
        }

        private Task<HttpResponseMessage> Senden(string aktion, Dictionary<string, string> felder = null, string herkunft = Lokal)
        {
            var anfrage = new HttpRequestMessage(HttpMethod.Post, "/_verwaltung" + aktion)
            {
                Content = new FormUrlEncodedContent(felder ?? new Dictionary<string, string> { ["x"] = "1" })
            };
            if (herkunft != null) anfrage.Headers.TryAddWithoutValidation("Origin", herkunft);
            return client.SendAsync(anfrage);
        }

        private async Task<string> Einrichten(int konten = 3)
        {
            var antwort = await Senden("/schluessel/anlegen");
            antwort.StatusCode.Should().Be(HttpStatusCode.OK);
            var code = Regex.Match(await antwort.Content.ReadAsStringAsync(), "class=\"code\">([^<]+)<").Groups[1].Value;
            for (var i = 1; i <= konten; i++)
            {
                (await Senden("/konten/hinzufuegen", new Dictionary<string, string>
                {
                    ["art"] = "ordner", ["name"] = $"K{i}", ["pfad"] = Path.Combine(ordner, $"k{i}")
                })).StatusCode.Should().Be(HttpStatusCode.SeeOther);
            }
            return code;
        }

        [Test]
        public async Task OhneSchluessel_LaufwerkNichtBereit_VerwaltungDa()
        {
            await halter.Neuaufbauen();

            (await client.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var seite = await client.GetStringAsync("/_verwaltung/");
            seite.Should().Contain("Neuen Schlüssel anlegen");
        }

        [Test]
        public async Task Einrichten_DanachLaufwerkBereit()
        {
            var code = await Einrichten();

            code.Should().MatchRegex("^([0-9A-Z]{4}-){13}[0-9A-Z]{4}$");
            halter.Dateisystem.Should().NotBeNull(halter.Fehler);
            (await client.PutAsync("/a.txt", new StringContent("hallo"))).StatusCode.Should().Be(HttpStatusCode.Created);
            (await client.GetStringAsync("/a.txt")).Should().Be("hallo");
            Directory.GetFiles(Path.Combine(ordner, "k1"), "*", SearchOption.AllDirectories).Should().NotBeEmpty();
        }

        [Test]
        public async Task Einstellungen_UeberstehenNeustart()
        {
            await Einrichten();
            await client.PutAsync("/a.txt", new StringContent("hallo"));

            Starten();
            await halter.Neuaufbauen();

            halter.Dateisystem.Should().NotBeNull(halter.Fehler);
            (await client.GetStringAsync("/a.txt")).Should().Be("hallo");
        }

        [Test]
        public async Task Wiederherstellungscode_StelltSchluesselWiederHer()
        {
            var code = await Einrichten();
            await client.PutAsync("/a.txt", new StringContent("hallo"));
            File.Delete(halter.RaidKonfiguration.SchluesselPfad);
            Starten();

            (await Senden("/schluessel/wiederherstellen", new Dictionary<string, string> { ["code"] = code }))
                .StatusCode.Should().Be(HttpStatusCode.SeeOther);

            (await client.GetStringAsync("/a.txt")).Should().Be("hallo");
        }

        [TestCase(null)]
        [TestCase("http://evil.example")]
        public async Task Aenderung_VonFremderSeite_Abgewiesen(string herkunft)
        {
            (await Senden("/schluessel/anlegen", herkunft: herkunft)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            halter.SchluesselVorhanden.Should().BeFalse();
        }

        [Test]
        public async Task FremderHostname_Abgewiesen()
        {
            var anfrage = new HttpRequestMessage(HttpMethod.Get, "/_verwaltung/");
            anfrage.Headers.Host = "evil.example";

            (await client.SendAsync(anfrage)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [Test]
        public async Task Heimnetz_OhneAnmeldung_Abgewiesen()
        {
            absender = IPAddress.Parse("192.168.1.20");

            (await client.GetAsync("/_verwaltung/")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [Test]
        public async Task Seite_SchuetztVorEinbettungUndZwischenspeicher()
        {
            var antwort = await client.GetAsync("/_verwaltung/");

            antwort.Headers.CacheControl!.NoStore.Should().BeTrue();
            antwort.Headers.GetValues("X-Frame-Options").Single().Should().Be("DENY");
        }

        [Test]
        public async Task ZuVieleBloecke_Abgewiesen()
        {
            await Einrichten();

            var antwort = await Senden("/raid", new Dictionary<string, string> { ["name"] = "WebRaid", ["k"] = "3", ["m"] = "1", ["aufbewahrung"] = "7", ["cache"] = "0" });

            antwort.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await antwort.Content.ReadAsStringAsync()).Should().Contain("nur 3");
        }

        [Test]
        public async Task NameNachSchluessel_NichtAenderbar()
        {
            await Einrichten();

            var antwort = await Senden("/raid", new Dictionary<string, string> { ["name"] = "Anders", ["k"] = "2", ["m"] = "1", ["aufbewahrung"] = "7", ["cache"] = "0" });

            antwort.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        [Test]
        public async Task Ausfallgruppe_ZaehltAlsEins()
        {
            await Einrichten(0);
            foreach (var (name, gruppe) in new[] { ("A", "UI"), ("B", "UI"), ("C", "") })
            {
                await Senden("/konten/hinzufuegen", new Dictionary<string, string>
                {
                    ["art"] = "ordner", ["name"] = name, ["pfad"] = Path.Combine(ordner, name), ["gruppe"] = gruppe
                });
            }

            var antwort = await Senden("/raid", new Dictionary<string, string> { ["name"] = "WebRaid", ["k"] = "2", ["m"] = "1", ["aufbewahrung"] = "7", ["cache"] = "0" });

            antwort.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            halter.RaidKonfiguration.Ausfallgruppen.Should().Contain("A", "UI");
        }

        [Test]
        public async Task WebDavKonto_PasswortVerschluesselt()
        {
            await Einrichten(0);

            (await Senden("/konten/hinzufuegen", new Dictionary<string, string>
            {
                ["art"] = "webdav", ["name"] = "Dav", ["url"] = "https://dav.example.org/webraid", ["benutzer"] = "ich", ["passwort"] = "Sehr-Geheim-123"
            })).StatusCode.Should().Be(HttpStatusCode.SeeOther);

            var datei = File.ReadAllText(werte["Einstellungen"]);
            datei.Should().NotContain("Sehr-Geheim-123");
            var konto = halter.Speicher.Laden().Konten.Single();
            halter.Schutz().Oeffnen(konto.PasswortGeschuetzt).Should().Be("Sehr-Geheim-123");
        }

        [Test]
        public async Task WebDavKonto_OhneHttps_Abgewiesen()
        {
            await Einrichten(0);

            var antwort = await Senden("/konten/hinzufuegen", new Dictionary<string, string>
            {
                ["art"] = "webdav", ["name"] = "Dav", ["url"] = "http://dav.example.org/webraid"
            });

            antwort.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        [Test]
        public async Task KontoTesten_Ordner()
        {
            await Einrichten();

            await Senden("/konten/testen", new Dictionary<string, string> { ["name"] = "K2" });

            halter.Testergebnisse["K2"].Should().StartWith("OK");
            Directory.GetFiles(Path.Combine(ordner, "k2", "t")).Should().BeEmpty("der Testeintrag wird wieder gelöscht");
        }

        [Test]
        public async Task KontoEntfernen()
        {
            await Einrichten(4);

            (await Senden("/konten/entfernen", new Dictionary<string, string> { ["name"] = "K4" })).StatusCode.Should().Be(HttpStatusCode.SeeOther);

            halter.Konten.Select(k => k.Name).Should().Equal("K1", "K2", "K3");
        }

        [Test]
        public async Task KontenAusAppsettings_Uebernehmen()
        {
            werte["LokalNode:Pfade:0:Name"] = "L1";
            werte["LokalNode:Pfade:0:Pfad"] = Path.Combine(ordner, "l1");
            werte["WebDavNode:Knoten:0:Name"] = "W1";
            werte["WebDavNode:Knoten:0:Url"] = "https://dav.example.org/x";
            werte["WebDavNode:Knoten:0:Benutzer"] = "ich";
            werte["WebDavNode:Knoten:0:Passwort"] = "Klartext-Passwort";
            werte["RaidNode:Ausfallgruppen:W1"] = "Anbieter";
            Starten();
            await Senden("/schluessel/anlegen");
            halter.Konten.Should().OnlyContain(k => k.AusAppsettings);

            // Ändern geht erst nach dem Übernehmen
            (await Senden("/konten/entfernen", new Dictionary<string, string> { ["name"] = "L1" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Senden("/konten/uebernehmen")).StatusCode.Should().Be(HttpStatusCode.SeeOther);

            var e = halter.Speicher.Laden();
            e.Konten.Select(k => k.Name).Should().BeEquivalentTo("W1", "L1");
            e.Konten.Single(k => k.Name == "W1").Ausfallgruppe.Should().Be("Anbieter");
            File.ReadAllText(werte["Einstellungen"]).Should().NotContain("Klartext-Passwort");
            halter.Schutz().Oeffnen(e.Konten.Single(k => k.Name == "W1").PasswortGeschuetzt).Should().Be("Klartext-Passwort");
            halter.Konten.Should().OnlyContain(k => !k.AusAppsettings);
        }

        [Test]
        public async Task HeimnetzBenutzer_AnlegenUndFreischalten()
        {
            (await Senden("/heimnetz", new Dictionary<string, string> { ["erlaubt"] = "ja" })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "ohne Benutzer");

            (await Senden("/heimnetz/benutzer", new Dictionary<string, string> { ["name"] = "thomas", ["passwort"] = "lang-genug-1", ["wiederholen"] = "lang-genug-1" }))
                .StatusCode.Should().Be(HttpStatusCode.SeeOther);
            (await Senden("/heimnetz", new Dictionary<string, string> { ["erlaubt"] = "ja" })).StatusCode.Should().Be(HttpStatusCode.SeeOther);

            halter.Optionen.NurLokal.Should().BeFalse();
            Passwort.Pruefen("lang-genug-1", halter.Optionen.Benutzer.Single().PasswortHash).Should().BeTrue();

            (await Senden("/heimnetz/entfernen", new Dictionary<string, string> { ["name"] = "thomas" })).StatusCode.Should().Be(HttpStatusCode.SeeOther);
            halter.Optionen.NurLokal.Should().BeTrue("ohne Benutzer wieder nur lokal");
        }

        [Test]
        public async Task PruefungUndLaufwerk_Gespeichert()
        {
            (await Senden("/pruefung", new Dictionary<string, string> { ["intervall"] = "14", ["laufwerk"] = "w" })).StatusCode.Should().Be(HttpStatusCode.SeeOther);

            var e = halter.Speicher.Laden();
            e.PruefIntervallTage.Should().Be(14);
            e.Laufwerk.Should().Be("W:");
        }

        [Test]
        public void EinstellungsSchutz_FalscherSchluesselOderVeraendert()
        {
            var a = new EinstellungsSchutz(new FesterSchluessel(Enumerable.Repeat((byte)1, 32).ToArray()));
            var b = new EinstellungsSchutz(new FesterSchluessel(Enumerable.Repeat((byte)2, 32).ToArray()));
            var geschuetzt = a.Schuetzen("geheim");

            a.Oeffnen(geschuetzt).Should().Be("geheim");
            a.Schuetzen("geheim").Should().NotBe(geschuetzt, "jedes Mal eine neue Nonce");
            ((Action)(() => b.Oeffnen(geschuetzt))).Should().Throw<CryptographicException>();
            var bytes = Convert.FromBase64String(geschuetzt[3..]);
            bytes[15] ^= 1;
            ((Action)(() => a.Oeffnen("v1:" + Convert.ToBase64String(bytes)))).Should().Throw<CryptographicException>();
            a.Schuetzen("").Should().BeNull();
        }
    }
}
