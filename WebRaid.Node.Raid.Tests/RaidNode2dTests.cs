using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Test.Extensions.Logging;

namespace WebRaid.Node.Raid.Tests
{
    /// <summary>
    /// Aufbewahrung alter Versionen und Prüflauf mit Reparatur
    /// </summary>
    public class RaidNode2dTests : BasisTestKlasse
    {
        private const int Segment = 64;
        private static readonly byte[] Schluessel = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        private static readonly TimeSpan Tage30 = TimeSpan.FromDays(30);

        private TestUhr uhr;

        public RaidNode2dTests() : base(LogLevel.Debug) { }

        [SetUp]
        public void SetUp() => uhr = new TestUhr();

        private RaidNode Raid(TestKnoten[] knoten, TimeSpan aufbewahrung = default, int k = 2, int m = 1) =>
            new RaidNode("Raid", knoten,
                new RaidOptionen { DatenBloecke = k, ParitaetsBloecke = m, SegmentGroesse = Segment, Aufbewahrung = aufbewahrung, Zeit = uhr },
                new FesterSchluessel(Schluessel), Lf.Logger<RaidNode>());

        private static TestKnoten[] Knoten(int anzahl) => Enumerable.Range(1, anzahl).Select(i => new TestKnoten($"K{i}")).ToArray();

        private static byte[] Daten(int laenge, int saat)
        {
            var daten = new byte[laenge];
            new Random(saat).NextBytes(daten);
            return daten;
        }

        private static async Task<byte[]> Lesen(Stream stream)
        {
            using (var kopie = new MemoryStream())
            {
                await stream.CopyToAsync(kopie);
                return kopie.ToArray();
            }
        }

        private static int Bloecke(IEnumerable<TestKnoten> knoten) => knoten.Sum(k => k.Inhalt.Keys.Count(a => a.StartsWith("b/")));

        private static Dictionary<string, byte[]>[] Stand(IEnumerable<TestKnoten> knoten) =>
            knoten.Select(k => k.Inhalt.ToDictionary(e => e.Key, e => (byte[])e.Value.Clone())).ToArray();

        #region Aufbewahrung

        [Test]
        public async Task Ueberschreiben_OhneAufbewahrung_LoeschtAlteBloecke()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));
            var nachErstem = Bloecke(knoten);

            await raid.Write("datei", new MemoryStream(Daten(100, 2)));

            Bloecke(knoten).Should().Be(nachErstem);
            (await raid.Versionen("datei")).Should().ContainSingle();
        }

        [Test]
        public async Task Ueberschreiben_MitAufbewahrung_AlteVersionBleibtLesbar()
        {
            var raid = Raid(Knoten(3), Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));
            uhr.Jetzt += TimeSpan.FromHours(1);
            await raid.Write("datei", new MemoryStream(Daten(150, 2)));

            var versionen = await raid.Versionen("datei");

            versionen.Should().HaveCount(2);
            versionen[0].Ersetzt.Should().BeNull("die erste ist die aktuelle");
            versionen[0].Laenge.Should().Be(150);
            versionen[1].Ersetzt.Should().Be(uhr.Jetzt);
            (await Lesen(await raid.Get("datei", versionen[1].Version))).Should().Equal(Daten(100, 1));
            (await Lesen(await raid.Get("datei"))).Should().Equal(Daten(150, 2));
        }

        [Test]
        public async Task Get_UnbekannteVersion_GibtNull()
        {
            var raid = Raid(Knoten(3), Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));

            (await raid.Get("datei", 99)).Should().BeNull();
            (await raid.Get("gibtsnicht", 1)).Should().BeNull();
        }

        [Test]
        public async Task Del_MitAufbewahrung_LaesstSichWiederherstellen()
        {
            var raid = Raid(Knoten(3), Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));

            (await raid.Del("datei")).Should().BeTrue();
            (await raid.Get("datei")).Should().BeNull();
            (await raid.Del("datei")).Should().BeFalse("schon gelöscht");

            var versionen = await raid.Versionen("datei");
            versionen.Should().ContainSingle().Which.Ersetzt.Should().NotBeNull();
            (await raid.Wiederherstellen("datei", versionen[0].Version)).Should().BeTrue();
            (await Lesen(await raid.Get("datei"))).Should().Equal(Daten(100, 1));
        }

        [Test]
        public async Task Del_MitAufbewahrung_NeuerInstanzBleibtGeloescht()
        {
            var knoten = Knoten(3);
            var register = new SpeicherVersionsregister();
            var raid = new RaidNode("Raid", knoten,
                new RaidOptionen { SegmentGroesse = Segment, Aufbewahrung = Tage30, Zeit = uhr, Versionsregister = register },
                new FesterSchluessel(Schluessel), Lf.Logger<RaidNode>());
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));
            await raid.Del("datei");

            (await Raid(knoten, Tage30).Get("datei")).Should().BeNull();
            (await raid.Get("datei")).Should().BeNull();
        }

        [Test]
        public async Task Wiederherstellen_HaeltDieBisherigeVersionAuch()
        {
            var raid = Raid(Knoten(3), Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));
            await raid.Write("datei", new MemoryStream(Daten(100, 2)));
            var erste = (await raid.Versionen("datei")).Last().Version;

            (await raid.Wiederherstellen("datei", erste)).Should().BeTrue();

            (await Lesen(await raid.Get("datei"))).Should().Equal(Daten(100, 1));
            (await raid.Versionen("datei")).Should().HaveCount(3);
        }

        [Test]
        public async Task Wiederherstellen_UnbekannteVersion_GibtFalse()
        {
            var raid = Raid(Knoten(3), Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));

            (await raid.Wiederherstellen("datei", 42)).Should().BeFalse();
        }

        [Test]
        public async Task Schreiben_NachLoeschen_UebernimmtAufbewahrteVersionen()
        {
            var raid = Raid(Knoten(3), Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));
            await raid.Del("datei");

            await raid.Write("datei", new MemoryStream(Daten(100, 2)));

            var versionen = await raid.Versionen("datei");
            versionen.Should().HaveCount(2);
            (await Lesen(await raid.Get("datei", versionen[1].Version))).Should().Equal(Daten(100, 1));
        }

        [Test]
        public async Task Aufbewahrung_Abgelaufen_VersionVerschwindetUndPruefenRaeumtAuf()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten, Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));
            var nurEine = Bloecke(knoten);
            await raid.Write("datei", new MemoryStream(Daten(100, 2)));
            Bloecke(knoten).Should().Be(2 * nurEine);

            uhr.Jetzt += Tage30;

            (await raid.Versionen("datei")).Should().ContainSingle();
            var ergebnis = await raid.Pruefen("datei");
            ergebnis.AbgelaufeneVersionen.Should().Be(1);
            Bloecke(knoten).Should().Be(nurEine);
            (await Lesen(await raid.Get("datei"))).Should().Equal(Daten(100, 2));
        }

        [Test]
        public async Task Aufbewahrung_Abgelaufen_BeimNaechstenSchreibenAufgeraeumt()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten, Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));
            var nurEine = Bloecke(knoten);
            await raid.Write("datei", new MemoryStream(Daten(100, 2)));

            uhr.Jetzt += Tage30 + TimeSpan.FromDays(1);
            await raid.Write("datei", new MemoryStream(Daten(100, 3)));

            Bloecke(knoten).Should().Be(2 * nurEine, "die aktuelle und die gerade ersetzte, nicht die abgelaufene");
        }

        [Test]
        public async Task GeloeschteDatei_NachAblauf_VerschwindetGanz()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten, Tage30);
            await raid.Write("datei", new MemoryStream(Daten(100, 1)));
            await raid.Del("datei");

            uhr.Jetzt += Tage30;
            var ergebnis = await raid.Pruefen("datei");

            ergebnis.Gefunden.Should().BeFalse();
            ergebnis.ManifestErneuert.Should().BeTrue();
            foreach (var kn in knoten) kn.Inhalt.Keys.Should().OnlyContain(a => a == "s/sperre" || a == "k/pruefung");
            (await raid.Versionen("datei")).Should().BeEmpty();
            (await raid.Get("datei")).Should().BeNull();
        }

        [Test]
        public void Aufbewahrung_Negativ_Wirft()
        {
            FluentActions.Invoking(() => Raid(Knoten(3), TimeSpan.FromDays(-1))).Should().Throw<ArgumentOutOfRangeException>();
        }

        #endregion

        #region Prüflauf

        [Test]
        public async Task Pruefen_AllesHeil_ÄndertNichts()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten);
            await raid.Write("datei", new MemoryStream(Daten(3 * Segment + 5, 1)));
            var vorher = Stand(knoten);

            var ergebnis = await raid.Pruefen("datei");

            ergebnis.Fehlerfrei.Should().BeTrue();
            ergebnis.Gefunden.Should().BeTrue();
            ergebnis.Bloecke.Should().Be(4 * 3);
            ergebnis.ManifestErneuert.Should().BeFalse();
            for (var i = 0; i < knoten.Length; i++)
                knoten[i].Inhalt.Where(e => e.Key != "s/sperre").Should().BeEquivalentTo(vorher[i].Where(e => e.Key != "s/sperre"));
        }

        [Test]
        public async Task Pruefen_UnbekannteDatei_NichtGefunden()
        {
            var ergebnis = await Raid(Knoten(3)).Pruefen("gibtsnicht");

            ergebnis.Gefunden.Should().BeFalse();
            ergebnis.Bloecke.Should().Be(0);
        }

        [Test]
        public async Task Pruefen_FehlenderBlock_WirdNeuAbgelegt()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten);
            await raid.Write("datei", new MemoryStream(Daten(50, 1)));
            var weg = knoten[0].Inhalt.Keys.Single(a => a.StartsWith("b/"));
            var original = knoten[0].Inhalt[weg];
            knoten[0].Inhalt.TryRemove(weg, out _);

            var ergebnis = await raid.Pruefen("datei");

            ergebnis.FehlendeBloecke.Should().Be(1);
            ergebnis.ReparierteBloecke.Should().Be(1);
            ergebnis.VerlegteBloecke.Should().Be(0);
            knoten[0].Inhalt[weg].Should().Equal(original);
            (await raid.Pruefen("datei")).Fehlerfrei.Should().BeTrue();
        }

        [Test]
        public async Task Pruefen_BeschaedigterBlock_WirdErsetzt()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten);
            await raid.Write("datei", new MemoryStream(Daten(50, 1)));
            var block = knoten[1].Inhalt.Keys.Single(a => a.StartsWith("b/"));
            var original = (byte[])knoten[1].Inhalt[block].Clone();
            knoten[1].Inhalt[block][0] ^= 0xFF;

            var ergebnis = await raid.Pruefen("datei");

            ergebnis.BeschaedigteBloecke.Should().Be(1);
            ergebnis.ReparierteBloecke.Should().Be(1);
            knoten[1].Inhalt[block].Should().Equal(original);
        }

        [Test]
        public async Task Pruefen_NurPruefen_SchreibtNichts()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten);
            await raid.Write("datei", new MemoryStream(Daten(50, 1)));
            knoten[0].Inhalt.TryRemove(knoten[0].Inhalt.Keys.Single(a => a.StartsWith("b/")), out _);
            var vorher = Stand(knoten);

            var ergebnis = await raid.Pruefen("datei", reparieren: false);

            ergebnis.FehlendeBloecke.Should().Be(1);
            ergebnis.ReparierteBloecke.Should().Be(0);
            ergebnis.Fehlerfrei.Should().BeFalse();
            for (var i = 0; i < knoten.Length; i++) knoten[i].Inhalt.Should().BeEquivalentTo(vorher[i]);
        }

        [Test]
        public async Task Pruefen_KnotenAusgefallen_VerlegtBloeckeUndUebersteht()
        {
            var knoten = Knoten(4);
            var raid = Raid(knoten);
            var daten = Daten(4 * Segment, 1);
            await raid.Write("datei", new MemoryStream(daten));

            knoten[0].Ausgefallen = true;
            var ergebnis = await raid.Pruefen("datei");
            ergebnis.VerlegteBloecke.Should().BeGreaterThan(0);
            ergebnis.ManifestErneuert.Should().BeTrue();

            // Ohne Verlegen wären Segmente mit Blöcken auf K1 und K2 jetzt verloren
            knoten[1].Ausgefallen = true;
            (await Lesen(await raid.Get("datei"))).Should().Equal(daten);
        }

        [Test]
        public async Task Pruefen_ZuVieleBloeckeWeg_MeldetVerlorenesSegment()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten);
            await raid.Write("datei", new MemoryStream(Daten(50, 1)));
            foreach (var kn in knoten.Take(2)) kn.Inhalt.TryRemove(kn.Inhalt.Keys.Single(a => a.StartsWith("b/")), out _);

            var ergebnis = await raid.Pruefen("datei");

            ergebnis.VerloreneSegmente.Should().Be(1);
            ergebnis.ReparierteBloecke.Should().Be(0);
        }

        [Test]
        public async Task Pruefen_ManifestTeilFehlt_WirdNeuGeschrieben()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten);
            await raid.Write("datei", new MemoryStream(Daten(50, 1)));
            var manifest = knoten[2].Inhalt.Keys.Single(a => a.StartsWith("m/"));
            knoten[2].Inhalt.TryRemove(manifest, out _);

            var ergebnis = await raid.Pruefen("datei");

            ergebnis.ManifestVollstaendig.Should().BeFalse();
            ergebnis.ManifestErneuert.Should().BeTrue();
            knoten[2].Inhalt.Should().ContainKey(manifest);
            (await raid.Pruefen("datei")).Fehlerfrei.Should().BeTrue();
            (await Lesen(await Raid(knoten).Get("datei"))).Should().Equal(Daten(50, 1));
        }

        [Test]
        public async Task Pruefen_PrueftAuchAufbewahrteVersionen()
        {
            var knoten = Knoten(3);
            var raid = Raid(knoten, Tage30);
            await raid.Write("datei", new MemoryStream(Daten(50, 1)));
            var alteBloecke = knoten.Select(k => k.Inhalt.Keys.Single(a => a.StartsWith("b/"))).ToArray();
            await raid.Write("datei", new MemoryStream(Daten(50, 2)));
            knoten[0].Inhalt.TryRemove(alteBloecke[0], out _);

            var ergebnis = await raid.Pruefen("datei");

            ergebnis.Bloecke.Should().Be(6);
            ergebnis.ReparierteBloecke.Should().Be(1);
            knoten[0].Inhalt.Should().ContainKey(alteBloecke[0]);
        }

        #endregion

        private sealed class TestUhr : TimeProvider
        {
            public DateTimeOffset Jetzt { get; set; } = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Jetzt;
        }
    }
}
