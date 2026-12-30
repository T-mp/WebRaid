using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Test.Extensions.Logging;
using WebRaid.Node.Raid;
using WebRaid.VDS;

namespace WebRaid.WebDavServer.Tests
{
    public class PruefdienstTests : BasisTestKlasse
    {
        private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        private static readonly TimeSpan Woche = TimeSpan.FromDays(7);
        private static readonly TimeSpan ZehnMinuten = TimeSpan.FromMinutes(10);

        public PruefdienstTests() : base(LogLevel.Debug) { }

        [Test]
        public void Wartezeit_NochNieGeprueft_KurzNachDemStart()
        {
            Pruefdienst.Wartezeit(null, Start, Start, Woche, ZehnMinuten).Should().Be(ZehnMinuten);
        }

        [Test]
        public void Wartezeit_ZuletztVorEinemTag_RestDerWoche()
        {
            Pruefdienst.Wartezeit(Start.AddDays(-1), Start, Start, Woche, ZehnMinuten).Should().Be(TimeSpan.FromDays(6));
        }

        [Test]
        public void Wartezeit_Ueberfaellig_NichtVorDerFrist()
        {
            Pruefdienst.Wartezeit(Start.AddDays(-30), Start, Start.AddMinutes(3), Woche, ZehnMinuten).Should().Be(TimeSpan.FromMinutes(7));
        }

        [Test]
        public void Wartezeit_NieNegativ()
        {
            Pruefdienst.Wartezeit(Start.AddDays(-30), Start, Start.AddHours(1), Woche, ZehnMinuten).Should().Be(TimeSpan.Zero);
        }

        [Test]
        public async Task EinmalPruefen_RepariertUndMerktZeitpunkt()
        {
            var knoten = Enumerable.Range(1, 3).Select(i => new TestKnoten($"K{i}")).ToArray();
            var raid = new RaidNode("Raid", knoten, new RaidOptionen { SegmentGroesse = 64 },
                new FesterSchluessel(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()), Lf.Logger<RaidNode>());
            var fs = new RaidDateisystem(raid, Lf.Logger<RaidDateisystem>());
            await fs.Schreiben("/a.txt", new MemoryStream(new byte[500]));
            var datei = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "letzte-pruefung");
            try
            {
                var dienst = new Pruefdienst(new FesteDateisystemQuelle(fs), new PruefOptionen { ZustandsDatei = datei }, Lf.Logger<Pruefdienst>());

                var ergebnis = await dienst.EinmalPruefen();

                ergebnis.Should().NotBeNull();
                ergebnis.Dateien.Should().Be(1);
                ergebnis.Fehlerfrei.Should().BeTrue();
                dienst.LetzterLauf.Should().NotBeNull();
                DateTimeOffset.Parse(File.ReadAllText(datei)).Should().Be(dienst.LetzterLauf.Value);
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(datei)!, true);
            }
        }
    }
}
