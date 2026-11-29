using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Test.Extensions.Logging;
using WebRaid.Node.Raid;
using WebRaid.VDS;

namespace WebRaid.WebDavServer.Tests
{
    /// <summary>
    /// Zugriff aus dem Heimnetz (z.B. auf den Pi): nur mit HTTPS und Anmeldung
    /// </summary>
    public class AnmeldungTests : BasisTestKlasse
    {
        private static readonly byte[] Schluessel = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        // Wenige Iterationen, damit die Tests schnell sind
        private static readonly string Hash = Passwort.Hashen("geheim", 1000);

        private TestServer server;
        private HttpClient client;
        private IPAddress absender;
        private string schema;

        public AnmeldungTests() : base(LogLevel.Debug) { }

        [SetUp]
        public void SetUp()
        {
            absender = IPAddress.Parse("192.168.1.20");
            schema = "https";
            Starten(new WebDavOptionen
            {
                NurLokal = false,
                Benutzer = { new WebDavBenutzer { Name = "thomas", PasswortHash = Hash } }
            });
        }

        private void Starten(WebDavOptionen optionen)
        {
            client?.Dispose();
            server?.Dispose();
            var knoten = Enumerable.Range(1, 3).Select(i => new TestKnoten($"K{i}")).ToArray();
            var raid = new RaidNode("Raid", knoten, new RaidOptionen { SegmentGroesse = 64 }, new FesterSchluessel(Schluessel), Lf.Logger<RaidNode>());
            var fs = new RaidDateisystem(raid, Lf.Logger<RaidDateisystem>());

            server = new TestServer(new WebHostBuilder()
                .ConfigureServices(s => s.AddSingleton(fs).AddSingleton(optionen).AddSingleton(Lf.Logger<WebDavMiddleware>()))
                .Configure(app =>
                {
                    app.Use((context, weiter) =>
                    {
                        context.Connection.RemoteIpAddress = absender;
                        context.Request.Scheme = schema;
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

        private Task<HttpResponseMessage> Senden(string methode, string pfad, string benutzer = null, string passwort = null,
            params (string Name, string Wert)[] koepfe)
        {
            var anfrage = new HttpRequestMessage(new HttpMethod(methode), pfad);
            if (benutzer != null)
            {
                anfrage.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{benutzer}:{passwort}")));
            }
            foreach (var (name, wert) in koepfe) anfrage.Headers.TryAddWithoutValidation(name, wert);
            return client.SendAsync(anfrage);
        }

        [Test]
        public async Task OhneAnmeldung_401MitAufforderung()
        {
            var antwort = await Senden("PROPFIND", "/");

            antwort.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            antwort.Headers.WwwAuthenticate.Single().Scheme.Should().Be("Basic");
        }

        [Test]
        public async Task RichtigesPasswort_Zugelassen()
        {
            (await Senden("OPTIONS", "/", "thomas", "geheim")).StatusCode.Should().Be(HttpStatusCode.OK);
            // zweites Mal aus dem Merker
            (await Senden("OPTIONS", "/", "thomas", "geheim")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [TestCase("thomas", "falsch")]
        [TestCase("unbekannt", "geheim")]
        [TestCase("", "geheim")]
        public async Task FalscheAnmeldung_Abgewiesen(string benutzer, string passwort)
        {
            (await Senden("OPTIONS", "/", benutzer, passwort)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Test]
        public async Task KaputterKopf_Abgewiesen()
        {
            (await Senden("OPTIONS", "/", null, null, ("Authorization", "Basic %%%"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Test]
        public async Task OhneHttps_Abgewiesen()
        {
            schema = "http";

            (await Senden("OPTIONS", "/", "thomas", "geheim")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [Test]
        public async Task OhneHttps_WennErlaubt_Zugelassen()
        {
            schema = "http";
            Starten(new WebDavOptionen
            {
                NurLokal = false,
                UnsicheresHttpErlauben = true,
                Benutzer = { new WebDavBenutzer { Name = "thomas", PasswortHash = Hash } }
            });

            (await Senden("OPTIONS", "/", "thomas", "geheim")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public async Task FremderOrigin_TrotzAnmeldungAbgewiesen()
        {
            var antwort = await Senden("DELETE", "/x", "thomas", "geheim", ("Origin", "https://attacker.example"));

            antwort.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [Test]
        public async Task EigenerRechner_OhneAnmeldung()
        {
            absender = IPAddress.Loopback;
            schema = "http";

            (await Senden("OPTIONS", "/")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public async Task NurLokal_HeimnetzTrotzAnmeldungAbgewiesen()
        {
            Starten(new WebDavOptionen { NurLokal = true, Benutzer = { new WebDavBenutzer { Name = "thomas", PasswortHash = Hash } } });

            (await Senden("OPTIONS", "/", "thomas", "geheim")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [Test]
        public void OhneBenutzer_StartAbgebrochen()
        {
            Action starten = () => Starten(new WebDavOptionen { NurLokal = false });

            starten.Should().Throw<InvalidOperationException>().WithMessage("*Benutzer*");
        }

        [Test]
        public void Passwort_HashUndPruefen()
        {
            var hash = Passwort.Hashen("Pässwört", 1000);

            hash.Should().StartWith("pbkdf2-sha256$1000$");
            Passwort.Pruefen("Pässwört", hash).Should().BeTrue();
            Passwort.Pruefen("Passwort", hash).Should().BeFalse();
            Passwort.Hashen("Pässwört", 1000).Should().NotBe(hash, "das Salz ist zufällig");
        }

        [Test]
        public void Passwort_FalschesFormat()
        {
            Action pruefen = () => Passwort.Pruefen("x", "klartext");

            pruefen.Should().Throw<FormatException>();
        }
    }
}
