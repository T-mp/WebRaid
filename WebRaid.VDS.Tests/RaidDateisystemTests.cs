using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Test.Extensions.Logging;
using WebRaid.Abstraction.Speicher;
using WebRaid.Node.Raid;

namespace WebRaid.VDS.Tests
{
    public class RaidDateisystemTests : BasisTestKlasse
    {
        private static readonly byte[] Schluessel = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        private static readonly TimeSpan Tage30 = TimeSpan.FromDays(30);

        private TestKnoten[] knoten;
        private TestUhr uhr;

        public RaidDateisystemTests() : base(LogLevel.Debug) { }

        [SetUp]
        public void SetUp()
        {
            knoten = Enumerable.Range(1, 3).Select(i => new TestKnoten($"K{i}")).ToArray();
            uhr = new TestUhr();
        }

        private RaidDateisystem System(TimeSpan aufbewahrung = default)
        {
            var raid = new RaidNode("Raid", knoten,
                new RaidOptionen { DatenBloecke = 2, ParitaetsBloecke = 1, SegmentGroesse = 64, Aufbewahrung = aufbewahrung, Zeit = uhr },
                new FesterSchluessel(Schluessel), Lf.Logger<RaidNode>());
            return new RaidDateisystem(raid, Lf.Logger<RaidDateisystem>(), uhr);
        }

        private static Stream Text(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

        private static async Task<string> Text(Task<Stream> stream)
        {
            using var leser = new StreamReader(await stream);
            return await leser.ReadToEndAsync();
        }

        private int Manifeste(int knotenNr = 0) => knoten[knotenNr].Inhalt.Keys.Count(a => a.StartsWith("m/"));

        #region Grundfunktionen

        [Test]
        public async Task LeeresRaid_WurzelIstLeererOrdner()
        {
            var fs = System();

            (await fs.Auflisten("/")).Should().BeEmpty();
            (await fs.Info("/")).Art.Should().Be(EintragsArt.Ordner);
            (await fs.Info("/gibtsnicht")).Should().BeNull();
        }

        [Test]
        public async Task OrdnerAnlegen_LegtAlleEbenenAn_UndIstWiederholbar()
        {
            var fs = System();

            await fs.OrdnerAnlegen("/a/b/c");
            await fs.OrdnerAnlegen("a\\b");

            (await fs.Auflisten("/")).Select(e => e.Name).Should().Equal("a");
            (await fs.Auflisten("/a/b")).Should().ContainSingle().Which.Pfad.Should().Be("/a/b/c");
            (await fs.Info("/a/b/c")).Art.Should().Be(EintragsArt.Ordner);
        }

        [Test]
        public async Task Schreiben_DannLesen()
        {
            var fs = System();
            await fs.OrdnerAnlegen("/dokumente");
            uhr.Jetzt += TimeSpan.FromMinutes(5);

            await fs.Schreiben("/dokumente/brief.txt", Text("Sehr geehrte Damen und Herren, " + new string('x', 200)));

            (await Text(fs.Lesen("/dokumente/brief.txt"))).Should().StartWith("Sehr geehrte");
            var info = await fs.Info("/dokumente/brief.txt");
            info.Art.Should().Be(EintragsArt.Datei);
            info.Laenge.Should().Be(231);
            info.Geaendert.Should().Be(uhr.Jetzt);
            (await fs.Auflisten("/dokumente")).Should().ContainSingle().Which.Name.Should().Be("brief.txt");
        }

        [Test]
        public async Task Ueberschreiben_EinEintrag_NeuerInhalt()
        {
            var fs = System();
            await fs.Schreiben("/a.txt", Text("alt"));

            await fs.Schreiben("/A.TXT", Text("neu"));

            (await fs.Auflisten("/")).Should().ContainSingle().Which.Name.Should().Be("a.txt", "die Schreibweise des ersten Anlegens bleibt");
            (await Text(fs.Lesen("/a.txt"))).Should().Be("neu");
        }

        [Test]
        public async Task NeueInstanz_SiehtAlles()
        {
            await System().OrdnerAnlegen("/fotos/2026");
            var fs = System();
            await fs.Schreiben("/fotos/2026/urlaub.jpg", Text("Strand"));

            var neu = System();

            (await neu.Auflisten("/fotos/2026")).Should().ContainSingle();
            (await Text(neu.Lesen("/fotos/2026/urlaub.jpg"))).Should().Be("Strand");
        }

        [Test]
        public async Task Fehlerfaelle()
        {
            var fs = System();
            await fs.Schreiben("/datei", Text("x"));
            await fs.OrdnerAnlegen("/ordner");

            await fs.Invoking(f => f.Schreiben("/fehlt/datei", Text("x"))).Should().ThrowAsync<DirectoryNotFoundException>();
            await fs.Invoking(f => f.Schreiben("/ordner", Text("x"))).Should().ThrowAsync<IOException>().WithMessage("*Ordner*");
            await fs.Invoking(f => f.OrdnerAnlegen("/datei/unter")).Should().ThrowAsync<IOException>().WithMessage("*Datei*");
            await fs.Invoking(f => f.Lesen("/ordner")).Should().ThrowAsync<FileNotFoundException>();
            await fs.Invoking(f => f.Lesen("/fehlt")).Should().ThrowAsync<FileNotFoundException>();
            await fs.Invoking(f => f.Auflisten("/datei")).Should().ThrowAsync<DirectoryNotFoundException>();
            await fs.Invoking(f => f.Schreiben("/a/../b", Text("x"))).Should().ThrowAsync<ArgumentException>();
            await fs.Invoking(f => f.Loeschen("/")).Should().ThrowAsync<IOException>();
        }

        #endregion

        #region Verschieben und Löschen

        [Test]
        public async Task Verschieben_InAnderenOrdner()
        {
            var fs = System();
            await fs.OrdnerAnlegen("/eingang");
            await fs.OrdnerAnlegen("/archiv");
            await fs.Schreiben("/eingang/rechnung.pdf", Text("42 Euro"));

            await fs.Verschieben("/eingang/rechnung.pdf", "/archiv/rechnung-2026.pdf");

            (await fs.Auflisten("/eingang")).Should().BeEmpty();
            (await Text(fs.Lesen("/archiv/rechnung-2026.pdf"))).Should().Be("42 Euro");
            (await Text(System().Lesen("/archiv/rechnung-2026.pdf"))).Should().Be("42 Euro");
        }

        [Test]
        public async Task Verschieben_OrdnerMitInhalt_UndNurSchreibweise()
        {
            var fs = System();
            await fs.OrdnerAnlegen("/a/b");
            await fs.Schreiben("/a/b/x.txt", Text("x"));

            await fs.Verschieben("/a", "/neu");
            await fs.Verschieben("/neu/b", "/neu/B");

            (await Text(fs.Lesen("/neu/B/x.txt"))).Should().Be("x");
            (await fs.Auflisten("/neu")).Should().ContainSingle().Which.Name.Should().Be("B");
        }

        [Test]
        public async Task Verschieben_Fehlerfaelle()
        {
            var fs = System();
            await fs.OrdnerAnlegen("/a/b");
            await fs.Schreiben("/x", Text("x"));
            await fs.Schreiben("/y", Text("y"));

            await fs.Invoking(f => f.Verschieben("/a", "/a/b/c")).Should().ThrowAsync<IOException>().WithMessage("*sich selbst*");
            await fs.Invoking(f => f.Verschieben("/x", "/y")).Should().ThrowAsync<IOException>().WithMessage("*schon*");
            await fs.Invoking(f => f.Verschieben("/x", "/a/b")).Should().ThrowAsync<IOException>();
            await fs.Invoking(f => f.Verschieben("/fehlt", "/z")).Should().ThrowAsync<FileNotFoundException>();
            await fs.Invoking(f => f.Verschieben("/x", "/fehlt/z")).Should().ThrowAsync<DirectoryNotFoundException>();
        }

        [Test]
        public async Task Verschieben_Ueberschreiben_ErsetztZiel()
        {
            var fs = System();
            await fs.Schreiben("/x", Text("x"));
            await fs.Schreiben("/y", Text("y"));

            await fs.Verschieben("/x", "/y", ueberschreiben: true);

            (await fs.Auflisten("/")).Should().ContainSingle();
            (await Text(fs.Lesen("/y"))).Should().Be("x");
        }

        [Test]
        public async Task Loeschen_OhneAufbewahrung_EntferntAllesAusDemRaid()
        {
            var fs = System();
            await fs.Schreiben("/leer.txt", Text(""));
            await fs.Loeschen("/leer.txt");
            var nurWurzel = Manifeste();
            await fs.OrdnerAnlegen("/a/b");
            await fs.Schreiben("/a/b/x.txt", Text("x"));
            await fs.Schreiben("/a/y.txt", Text("y"));

            await fs.Invoking(f => f.Loeschen("/a")).Should().ThrowAsync<IOException>().WithMessage("*nicht leer*");
            await fs.Loeschen("/a", rekursiv: true);

            (await fs.Auflisten("/")).Should().BeEmpty();
            Manifeste().Should().Be(nurWurzel, "nur der Wurzelordner bleibt");
            await fs.Invoking(f => f.Loeschen("/a")).Should().ThrowAsync<FileNotFoundException>();
        }

        #endregion

        #region Papierkorb und Versionen

        [Test]
        public async Task Papierkorb_GeloeschteDateiWiederherstellen()
        {
            var fs = System(Tage30);
            await fs.Schreiben("/wichtig.txt", Text("nicht verlieren"));

            await fs.Loeschen("/wichtig.txt");

            (await fs.Auflisten("/")).Should().BeEmpty();
            var korb = await fs.Papierkorb("/");
            korb.Should().ContainSingle().Which.Geloescht.Should().Be(uhr.Jetzt);
            await fs.Wiederherstellen("/wichtig.txt");
            (await Text(fs.Lesen("/wichtig.txt"))).Should().Be("nicht verlieren");
            (await fs.Papierkorb("/")).Should().BeEmpty();
        }

        [Test]
        public async Task Papierkorb_OrdnerSamtInhaltWiederherstellen()
        {
            var fs = System(Tage30);
            await fs.OrdnerAnlegen("/projekt/quellen");
            await fs.Schreiben("/projekt/quellen/a.cs", Text("class A {}"));

            await fs.Loeschen("/projekt", rekursiv: true);
            await fs.Wiederherstellen("/projekt");

            (await Text(fs.Lesen("/projekt/quellen/a.cs"))).Should().Be("class A {}");
        }

        [Test]
        public async Task Papierkorb_NameWiederBelegt_Wirft()
        {
            var fs = System(Tage30);
            await fs.Schreiben("/a", Text("alt"));
            await fs.Loeschen("/a");
            await fs.Schreiben("/a", Text("neu"));

            await fs.Invoking(f => f.Wiederherstellen("/a")).Should().ThrowAsync<IOException>();
            await fs.Invoking(f => f.Wiederherstellen("/b")).Should().ThrowAsync<FileNotFoundException>();
        }

        [Test]
        public async Task Papierkorb_NachAblauf_LeertDerPrueflauf()
        {
            var fs = System(Tage30);
            await fs.Schreiben("/bleibt", Text("b"));
            var vorher = Manifeste();
            await fs.OrdnerAnlegen("/weg");
            await fs.Schreiben("/weg/datei", Text("w"));
            await fs.Loeschen("/weg", rekursiv: true);

            uhr.Jetzt += Tage30;
            (await fs.Papierkorb("/")).Should().BeEmpty("abgelaufen");
            var ergebnis = await fs.AllesPruefen();

            ergebnis.EndgueltigGeloescht.Should().Be(1);
            Manifeste().Should().Be(vorher);
            await fs.Invoking(f => f.Wiederherstellen("/weg")).Should().ThrowAsync<FileNotFoundException>();
        }

        [Test]
        public async Task Versionen_UeberDenPfad()
        {
            var fs = System(Tage30);
            await fs.Schreiben("/notiz.txt", Text("erste Fassung"));
            await fs.Schreiben("/notiz.txt", Text("zweite"));

            var versionen = await fs.Versionen("/notiz.txt");

            versionen.Should().HaveCount(2);
            (await Text(fs.Lesen("/notiz.txt", versionen[1].Version))).Should().Be("erste Fassung");
            (await fs.VersionWiederherstellen("/notiz.txt", versionen[1].Version)).Should().BeTrue();
            (await Text(fs.Lesen("/notiz.txt"))).Should().Be("erste Fassung");
            (await fs.Info("/notiz.txt")).Laenge.Should().Be(13);
        }

        [Test]
        public async Task Versionen_BleibenNachVerschieben()
        {
            var fs = System(Tage30);
            await fs.Schreiben("/a", Text("1"));
            await fs.Schreiben("/a", Text("2"));

            await fs.Verschieben("/a", "/b");

            (await fs.Versionen("/b")).Should().HaveCount(2);
        }

        #endregion

        #region Redundanz

        [Test]
        public async Task Redundanz_WirdVererbt()
        {
            var fs = System();
            await fs.OrdnerAnlegen("/fotos/2026");
            await fs.OrdnerAnlegen("/dokumente");

            await fs.RedundanzSetzen("/fotos", new Redundanz(1, 2));

            (await fs.WirksameRedundanz("/fotos/2026/bild.jpg")).Should().Be(new Redundanz(1, 2));
            (await fs.WirksameRedundanz("/fotos")).Should().Be(new Redundanz(1, 2));
            (await fs.WirksameRedundanz("/dokumente/brief.txt")).Should().Be(new Redundanz(2, 1));

            await fs.RedundanzSetzen("/fotos", null);
            (await fs.WirksameRedundanz("/fotos/2026/bild.jpg")).Should().Be(new Redundanz(2, 1));
        }

        [Test]
        public async Task Redundanz_ZuHoch_Wirft()
        {
            var fs = System();

            await fs.Invoking(f => f.RedundanzSetzen("/", new Redundanz(2, 2))).Should().ThrowAsync<ArgumentException>().WithMessage("*Ausfallgruppen*");
            await fs.Invoking(f => f.RedundanzSetzen("/", new Redundanz(0, 1))).Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        [Test]
        public async Task Redundanz_HoeherEingestellt_UebstehtMehrAusfaelle()
        {
            knoten = Enumerable.Range(1, 4).Select(i => new TestKnoten($"K{i}")).ToArray();
            var fs = System();
            await fs.OrdnerAnlegen("/wichtig");
            await fs.RedundanzSetzen("/wichtig", new Redundanz(1, 2));
            var inhalt = new string('w', 500);
            await fs.Schreiben("/wichtig/testament.txt", Text(inhalt));

            knoten[0].Ausgefallen = true;
            knoten[1].Ausgefallen = true;

            (await Text(System().Lesen("/wichtig/testament.txt"))).Should().Be(inhalt, "Ordner überstehen alles bis auf zwei Knoten, die Datei hat m = 2");
        }

        #endregion

        #region Prüflauf

        [Test]
        public async Task AllesPruefen_ReparierUndZaehlt()
        {
            var fs = System();
            await fs.OrdnerAnlegen("/a");
            await fs.Schreiben("/a/x", Text(new string('x', 300)));
            await fs.Schreiben("/y", Text("y"));
            var block = knoten[0].Inhalt.Keys.First(a => a.StartsWith("b/"));
            knoten[0].Inhalt.TryRemove(block, out _);

            var ergebnis = await fs.AllesPruefen();

            ergebnis.Ordner.Should().Be(2);
            ergebnis.Dateien.Should().Be(2);
            ergebnis.FehlendeBloecke.Should().Be(1);
            ergebnis.ReparierteBloecke.Should().Be(1);
            knoten[0].Inhalt.Should().ContainKey(block);
            (await fs.AllesPruefen()).Fehlerfrei.Should().BeTrue();
        }

        [Test]
        public async Task AllesPruefen_MeldetVerloreneDatei()
        {
            var fs = System();
            await fs.Schreiben("/heil", Text("h"));
            var vorher = knoten.Select(k => k.Inhalt.Keys.ToHashSet()).ToArray();
            await fs.Schreiben("/kaputt", Text("k"));
            for (var i = 0; i < 2; i++)
            {
                foreach (var neu in knoten[i].Inhalt.Keys.Where(a => a.StartsWith("b/") && !vorher[i].Contains(a)).ToList())
                {
                    knoten[i].Inhalt.TryRemove(neu, out _);
                }
            }
            // Dabei ging auch die neue Fassung des Wurzelordners kaputt; ein weiterer Eintrag schreibt ihn heil neu
            await fs.OrdnerAnlegen("/z");

            var ergebnis = await System().AllesPruefen(reparieren: false);

            ergebnis.Verloren.Should().Contain("/kaputt");
            ergebnis.Verloren.Should().NotContain("/heil");
        }

        #endregion

        private sealed class TestUhr : TimeProvider
        {
            public DateTimeOffset Jetzt { get; set; } = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Jetzt;
        }

        private sealed class TestKnoten : IRawNode
        {
            public TestKnoten(string name) => Name = name;

            public ConcurrentDictionary<string, byte[]> Inhalt { get; } = new ConcurrentDictionary<string, byte[]>();
            public bool Ausgefallen { get; set; }
            public string Name { get; }

            public Task<Stream> Get(string adresse)
            {
                Pruefen();
                return Task.FromResult<Stream>(Inhalt.TryGetValue(adresse, out var daten) ? new MemoryStream(daten, false) : null);
            }

            public async Task<bool> Write(string adresse, Stream input)
            {
                Pruefen();
                using var kopie = new MemoryStream();
                await input.CopyToAsync(kopie);
                Inhalt[adresse] = kopie.ToArray();
                return true;
            }

            public Task<bool> Del(string adresse)
            {
                Pruefen();
                return Task.FromResult(Inhalt.TryRemove(adresse, out _));
            }

            private void Pruefen()
            {
                if (Ausgefallen) throw new IOException($"{Name} ist nicht erreichbar");
            }
        }
    }
}
