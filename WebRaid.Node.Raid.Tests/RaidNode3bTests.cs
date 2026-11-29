using System;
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
    /// Lesen ohne alles zu laden und lokaler Zwischenspeicher
    /// </summary>
    public class RaidNode3bTests : BasisTestKlasse
    {
        private const int Segment = 64;
        private static readonly byte[] Schluessel = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

        private TestKnoten[] knoten;
        private string ordner;

        public RaidNode3bTests() : base(LogLevel.Debug) { }

        [SetUp]
        public void SetUp()
        {
            knoten = Enumerable.Range(1, 3).Select(i => new TestKnoten($"K{i}")).ToArray();
            ordner = Path.Combine(Path.GetTempPath(), "WebRaid-Cache-" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(ordner)) Directory.Delete(ordner, true);
        }

        private DateiSegmentCache Cache(long max = 1 << 20) => new DateiSegmentCache(ordner, max, Lf.Logger<DateiSegmentCache>());

        private RaidNode Raid(ISegmentCache cache = null) => new RaidNode("Raid", knoten,
            new RaidOptionen { DatenBloecke = 2, ParitaetsBloecke = 1, SegmentGroesse = Segment, SegmentCache = cache },
            new FesterSchluessel(Schluessel), Lf.Logger<RaidNode>());

        private static byte[] Daten(int laenge, int saat = 1)
        {
            var daten = new byte[laenge];
            new Random(saat).NextBytes(daten);
            return daten;
        }

        private static async Task<byte[]> Lesen(Stream stream)
        {
            using var kopie = new MemoryStream();
            await stream.CopyToAsync(kopie);
            return kopie.ToArray();
        }

        #region Oeffnen

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(Segment)]
        [TestCase(5 * Segment + 7)]
        public async Task Oeffnen_LiefertDenInhalt(int laenge)
        {
            var raid = Raid();
            var daten = Daten(laenge);
            await raid.Write("datei", new MemoryStream(daten));

            using var stream = await raid.Oeffnen("datei");

            stream.Length.Should().Be(laenge);
            stream.CanSeek.Should().BeTrue();
            (await Lesen(stream)).Should().Equal(daten);
        }

        [Test]
        public async Task Oeffnen_Springen_LiestNurDasNoetigeSegment()
        {
            var raid = Raid();
            var daten = Daten(10 * Segment);
            await raid.Write("datei", new MemoryStream(daten));
            using var stream = await raid.Oeffnen("datei");
            var vorher = knoten.Sum(k => k.Lesezugriffe);

            stream.Seek(7 * Segment + 10, SeekOrigin.Begin);
            var teil = new byte[20];
            (await stream.ReadAsync(teil)).Should().Be(20);

            teil.Should().Equal(daten.Skip(7 * Segment + 10).Take(20));
            (knoten.Sum(k => k.Lesezugriffe) - vorher).Should().Be(3, "nur die drei Blöcke eines Segments");
        }

        [Test]
        public async Task Oeffnen_UeberSegmentgrenze()
        {
            var raid = Raid();
            var daten = Daten(3 * Segment);
            await raid.Write("datei", new MemoryStream(daten));
            using var stream = await raid.Oeffnen("datei");

            stream.Position = Segment - 5;
            var gelesen = new byte[10];
            var n = 0;
            while (n < 10) n += await stream.ReadAsync(gelesen.AsMemory(n));

            gelesen.Should().Equal(daten.Skip(Segment - 5).Take(10));
        }

        [Test]
        public async Task Oeffnen_UnbekannteDatei_GibtNull()
        {
            (await Raid().Oeffnen("gibtsnicht")).Should().BeNull();
        }

        #endregion

        #region Cache

        [Test]
        public async Task Cache_NachSchreiben_LesenOhneBloeckeDerKnoten()
        {
            var raid = Raid(Cache());
            var daten = Daten(4 * Segment);
            await raid.Write("datei", new MemoryStream(daten));
            foreach (var kn in knoten)
                foreach (var block in kn.Inhalt.Keys.Where(a => a.StartsWith("b/")).ToList())
                    kn.Inhalt.TryRemove(block, out _);

            (await Lesen(await raid.Get("datei"))).Should().Equal(daten);
            (await Lesen(await raid.Oeffnen("datei"))).Should().Equal(daten);
        }

        [Test]
        public async Task Cache_EnthaeltKeinenKlartext()
        {
            var raid = Raid(Cache());
            var muster = System.Text.Encoding.UTF8.GetBytes("Kontonummer DE12 3456 7890");
            await raid.Write("datei", new MemoryStream(muster));

            foreach (var datei in Directory.GetFiles(ordner))
            {
                File.ReadAllBytes(datei).AsSpan().IndexOf(muster).Should().Be(-1);
            }
            Directory.GetFiles(ordner).Should().NotBeEmpty();
        }

        [Test]
        public async Task Cache_BeschaedigterEintrag_HoltVonDenKnoten()
        {
            var raid = Raid(Cache());
            var daten = Daten(Segment);
            await raid.Write("datei", new MemoryStream(daten));
            foreach (var datei in Directory.GetFiles(ordner))
            {
                var inhalt = File.ReadAllBytes(datei);
                inhalt[0] ^= 0xFF;
                File.WriteAllBytes(datei, inhalt);
            }

            (await Lesen(await raid.Get("datei"))).Should().Equal(daten);
        }

        [Test]
        public async Task Cache_FalscheLaenge_HoltVonDenKnoten()
        {
            var raid = Raid(Cache());
            var daten = Daten(Segment);
            await raid.Write("datei", new MemoryStream(daten));
            foreach (var datei in Directory.GetFiles(ordner)) File.WriteAllBytes(datei, new byte[3]);

            (await Lesen(await raid.Get("datei"))).Should().Equal(daten);
        }

        [Test]
        public void Cache_Obergrenze_VerdraengtAeltestes()
        {
            var cache = Cache(250);
            cache.Merken("a", new byte[100]);
            cache.Merken("b", new byte[100]);
            cache.Lesen("a").Should().NotBeNull();

            cache.Merken("c", new byte[100]);

            cache.Belegt.Should().BeLessThanOrEqualTo(250);
            cache.Lesen("b").Should().BeNull("am längsten nicht gebraucht");
            cache.Lesen("a").Should().NotBeNull();
            cache.Lesen("c").Should().NotBeNull();
        }

        [Test]
        public void Cache_UeberstehtNeustart()
        {
            var cache = Cache();
            cache.Merken("abc-1", new byte[] { 1, 2, 3 });

            var neu = Cache();

            neu.Belegt.Should().Be(3);
            neu.Lesen("abc-1").Should().Equal(1, 2, 3);
        }

        [Test]
        public void Cache_UngueltigerSchluessel_Wirft()
        {
            FluentActions.Invoking(() => Cache().Merken("../boese", new byte[1])).Should().Throw<ArgumentException>();
        }

        [Test]
        public void Cache_ZuGrosserEintrag_WirdIgnoriert()
        {
            var cache = Cache(10);
            cache.Merken("gross", new byte[11]);

            cache.Lesen("gross").Should().BeNull();
            cache.Belegt.Should().Be(0);
        }

        #endregion
    }
}
