using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WebRaid.Abstraction.Speicher;
using WebRaid.Node.Raid;
using WebRaid.Node.WebDav;
using WebRaid.VDS;
using WebRaid.WebDavServer;
using tmp.dotnet.Logging.Extensions.Interpolation;

namespace WebRaid.Verwaltung
{
    /// <summary>
    /// Ein Konto so, wie es gerade gilt (aus der Verwaltung oder aus der <c>appsettings.json</c>)
    /// </summary>
    public sealed record KontoAnsicht(string Name, string Art, string Ort, string Ausfallgruppe, bool AusAppsettings);

    /// <summary>
    /// Baut aus Konfiguration und <see cref="Einstellungen"/> Konten, RAID und Dateisystem und baut sie neu, wenn sich die
    /// Einstellungen ändern. Solange etwas fehlt (Schlüssel, Konten) oder nicht passt, gibt es kein Dateisystem und
    /// <see cref="Fehler"/> sagt warum; die Verwaltungsoberfläche funktioniert trotzdem.
    /// </summary>
    public sealed class RaidHalter : IDateisystemQuelle, IHostedService, IDisposable
    {
        private static readonly TimeSpan Wiederholung = TimeSpan.FromMinutes(1);

        private readonly IConfiguration konfiguration;
        private readonly EinstellungsSpeicher speicher;
        private readonly IHttpClientFactory http;
        private readonly ILoggerFactory loggerFactory;
        private readonly ILogger<RaidHalter> logger;
        private readonly SemaphoreSlim bauen = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, string> testergebnisse = new ConcurrentDictionary<string, string>();
        private Einstellungen einstellungen;
        private ISchluesselQuelle schluessel;
        private Timer wiederholen;

        /// <summary>Halter über <paramref name="konfiguration"/> und <paramref name="speicher"/></summary>
        public RaidHalter(IConfiguration konfiguration, EinstellungsSpeicher speicher, IHttpClientFactory http, ILoggerFactory loggerFactory)
        {
            this.konfiguration = konfiguration ?? throw new ArgumentNullException(nameof(konfiguration));
            this.speicher = speicher ?? throw new ArgumentNullException(nameof(speicher));
            this.http = http ?? throw new ArgumentNullException(nameof(http));
            this.loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
            logger = loggerFactory.CreateLogger<RaidHalter>();
            einstellungen = speicher.Laden();
            Fehler = "Wird gestartet";
        }

        /// <inheritdoc />
        public RaidDateisystem Dateisystem { get; private set; }

        /// <inheritdoc />
        public string Fehler { get; private set; }

        /// <summary>Der laufende RAID-Knoten, falls bereit</summary>
        public RaidNode Raid { get; private set; }

        /// <summary>Die zuletzt geladenen Einstellungen</summary>
        public Einstellungen Einstellungen => einstellungen;

        /// <summary>Der Speicher der Einstellungen</summary>
        public EinstellungsSpeicher Speicher => speicher;

        /// <inheritdoc />
        public WebDavOptionen Optionen
        {
            get
            {
                var basis = konfiguration.GetSection("WebDav").Get<WebDavOptionen>() ?? new WebDavOptionen();
                var heimnetz = einstellungen.Heimnetz;
                if (heimnetz != null)
                {
                    basis.NurLokal = !heimnetz.Erlaubt;
                    basis.Benutzer = heimnetz.Benutzer ?? new List<WebDavBenutzer>();
                }
                // Ohne Zugang lieber nur lokal als offen
                if (!basis.NurLokal && (basis.Benutzer == null || basis.Benutzer.Count == 0)) basis.NurLokal = true;
                return basis;
            }
        }

        #region Konfiguration

        /// <summary>Die RAID-Einstellungen, wie sie gerade gelten</summary>
        public RaidKonfiguration RaidKonfiguration
        {
            get
            {
                var k = konfiguration.GetSection("RaidNode").Get<RaidKonfiguration>() ?? new RaidKonfiguration();
                var raid = einstellungen.Raid;
                if (raid != null)
                {
                    k.Name = raid.Name;
                    k.DatenBloecke = raid.DatenBloecke;
                    k.ParitaetsBloecke = raid.ParitaetsBloecke;
                    k.AufbewahrungTage = raid.AufbewahrungTage;
                    k.CacheMB = raid.CacheMB;
                }
                if (einstellungen.Konten != null)
                {
                    k.Knoten = new List<string>();
                    k.Ausfallgruppen = einstellungen.Konten
                        .Where(konto => !string.IsNullOrWhiteSpace(konto.Ausfallgruppe))
                        .ToDictionary(konto => konto.Name, konto => konto.Ausfallgruppe.Trim());
                }
                return k;
            }
        }

        /// <summary>Die Konten, wie sie gerade gelten</summary>
        public IReadOnlyList<KontoAnsicht> Konten
        {
            get
            {
                if (einstellungen.Konten != null)
                {
                    return einstellungen.Konten
                        .Select(k => new KontoAnsicht(k.Name, k.Art, k.Art == Konto.Ordner ? k.Pfad : k.Url, k.Ausfallgruppe, false))
                        .ToList();
                }
                var gruppen = RaidKonfiguration.Ausfallgruppen;
                return konfiguration.GetSection("WebDavNode:Knoten").GetChildren()
                    .Select(s => new KontoAnsicht(s["Name"], Konto.WebDav, s["Url"], gruppen.GetValueOrDefault(s["Name"] ?? ""), true))
                    .Concat(konfiguration.GetSection("LokalNode:Pfade").GetChildren()
                        .Select(s => new KontoAnsicht(s["Name"], Konto.Ordner, s["Pfad"], gruppen.GetValueOrDefault(s["Name"] ?? ""), true)))
                    .ToList();
            }
        }

        /// <summary>Ergebnis des letzten Verbindungstests je Konto</summary>
        public IReadOnlyDictionary<string, string> Testergebnisse => testergebnisse;

        #endregion

        #region Schlüssel

        /// <summary>Es gibt eine Schlüsseldatei</summary>
        public bool SchluesselVorhanden => File.Exists(RaidKonfiguration.SchluesselPfad);

        /// <summary>
        /// Legt einen neuen Hauptschlüssel an und gibt den Wiederherstellungscode zurück (wird nirgends gespeichert)
        /// </summary>
        /// <exception cref="IOException">Wenn es schon eine Schlüsseldatei gibt</exception>
        public string SchluesselAnlegen()
        {
            var k = RaidKonfiguration;
            var code = Schluesseldatei.Anlegen(k.SchluesselPfad, k.SchutzErstellen());
            schluessel = null;
            return code;
        }

        /// <summary>Legt die Schlüsseldatei aus dem Wiederherstellungscode neu an</summary>
        public void SchluesselWiederherstellen(string code)
        {
            var k = RaidKonfiguration;
            Schluesseldatei.Wiederherstellen(k.SchluesselPfad, code, k.SchutzErstellen());
            schluessel = null;
        }

        /// <summary>Schutz für Zugangsdaten in den Einstellungen; braucht die Schlüsseldatei</summary>
        /// <exception cref="InvalidOperationException">Ohne Schlüsseldatei</exception>
        public EinstellungsSchutz Schutz() => new EinstellungsSchutz(SchluesselLaden());

        private ISchluesselQuelle SchluesselLaden()
        {
            if (schluessel != null) return schluessel;
            var k = RaidKonfiguration;
            if (!File.Exists(k.SchluesselPfad)) throw new InvalidOperationException("Es gibt noch keinen Schlüssel");
            return schluessel = Schluesseldatei.Laden(k.SchluesselPfad, k.SchutzErstellen());
        }

        #endregion

        #region Aufbauen

        /// <summary>Liest die Einstellungen neu, ohne das RAID neu aufzubauen (z.B. nach Änderungen am Heimnetz-Zugang)</summary>
        public void EinstellungenNeuLaden() => einstellungen = speicher.Laden();

        /// <summary>Liest die Einstellungen neu und baut Konten, RAID und Dateisystem neu auf</summary>
        public async Task Neuaufbauen()
        {
            await bauen.WaitAsync().ConfigureAwait(false);
            try
            {
                einstellungen = speicher.Laden();
                var (dateisystem, raid, fehler) = await Aufbauen().ConfigureAwait(false);
                Raid = raid;
                Dateisystem = dateisystem;
                Fehler = fehler;
                if (fehler == null) logger.Information($"RAID '{raid.Name:=Name}' bereit");
                else logger.Warning($"RAID nicht bereit: {fehler:=Fehler}");
            }
            finally
            {
                bauen.Release();
            }
        }

        private async Task<(RaidDateisystem, RaidNode, string)> Aufbauen()
        {
            var k = RaidKonfiguration;
            if (!File.Exists(k.SchluesselPfad)) return (null, null, "Es gibt noch keinen Schlüssel");

            List<IRawNode> knoten;
            ISchluesselQuelle quelle;
            try
            {
                quelle = SchluesselLaden();
                knoten = KontenErstellen(quelle);
            }
            catch (Exception e) when (e is IOException || e is CryptographicException || e is InvalidOperationException ||
                                      e is ArgumentException || e is FormatException || e is PlatformNotSupportedException)
            {
                return (null, null, e.Message);
            }
            if (knoten.Count == 0) return (null, null, "Es sind noch keine Konten eingetragen");

            try
            {
                var cache = k.CacheMB > 0
                    ? new DateiSegmentCache(k.CachePfad, k.CacheMB * 1024 * 1024, loggerFactory.CreateLogger<DateiSegmentCache>())
                    : null;
                var raid = Node.Raid.Initialisierung.Erstellen(k, knoten, loggerFactory.CreateLogger<RaidNode>(), cache, quelle);
                var fs = new RaidDateisystem(raid, loggerFactory.CreateLogger<RaidDateisystem>());
                // Probe: prüft den Schlüssel gegen die Knoten und ob genug erreichbar sind
                await fs.Auflisten("/").ConfigureAwait(false);
                return (fs, raid, null);
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is InvalidOperationException ||
                                      e is ArgumentException || e is HttpRequestException || e is JsonException ||
                                      e is TaskCanceledException)
            {
                return (null, null, e.Message);
            }
        }

        /// <summary>Erstellt die Knoten zu allen Konten</summary>
        private List<IRawNode> KontenErstellen(ISchluesselQuelle quelle)
        {
            if (einstellungen.Konten == null)
            {
                return konfiguration.GetSection("WebDavNode:Knoten").GetChildren().Select(s => WebDavErstellen(s))
                    .Concat(konfiguration.GetSection("LokalNode:Pfade").GetChildren().Select(OrdnerErstellen))
                    .ToList();
            }
            var schutz = new EinstellungsSchutz(quelle);
            return einstellungen.Konten.Select(k => KontoErstellen(k, schutz)).ToList();
        }

        /// <summary>Erstellt den Knoten zu einem Konto aus den Einstellungen</summary>
        internal IRawNode KontoErstellen(Konto konto, EinstellungsSchutz schutz)
        {
            var werte = new Dictionary<string, string> { ["Name"] = konto.Name };
            if (konto.Art == Konto.Ordner)
            {
                werte["Pfad"] = konto.Pfad;
                return OrdnerErstellen(Abschnitt(werte));
            }
            werte["Url"] = konto.Url;
            werte["Benutzer"] = konto.Benutzer;
            werte["Passwort"] = schutz.Oeffnen(konto.PasswortGeschuetzt);
            werte["UnsicheresHttpErlauben"] = konto.UnsicheresHttpErlauben ? "true" : "false";
            return WebDavErstellen(Abschnitt(werte));
        }

        private static IConfiguration Abschnitt(Dictionary<string, string> werte) =>
            new ConfigurationBuilder().AddInMemoryCollection(werte).Build();

        private IRawNode WebDavErstellen(IConfiguration abschnitt) =>
            new WebDavNode(abschnitt, http.CreateClient(nameof(WebDavNode)), loggerFactory.CreateLogger<WebDavNode>());

        private IRawNode OrdnerErstellen(IConfiguration abschnitt)
        {
            if (string.IsNullOrWhiteSpace(abschnitt["Pfad"])) throw new ArgumentException($"Konto '{abschnitt["Name"]}': Ordner fehlt");
            Directory.CreateDirectory(abschnitt["Pfad"]);
            return new Node.Lokal.Node(abschnitt, loggerFactory.CreateLogger<Node.Lokal.Node>());
        }

        /// <summary>
        /// Schreibt, liest und löscht einen kleinen Testeintrag auf dem Konto und merkt sich das Ergebnis
        /// </summary>
        public async Task<string> KontoTesten(string name)
        {
            string ergebnis;
            try
            {
                var konto = einstellungen.Konten?.FirstOrDefault(k => k.Name == name);
                IRawNode knoten;
                if (konto != null)
                {
                    knoten = KontoErstellen(konto, konto.Art == Konto.WebDav ? Schutz() : null);
                }
                else
                {
                    knoten = Raid == null ? null : KontenErstellen(SchluesselLaden()).FirstOrDefault(k => k.Name == name);
                    if (knoten == null) return testergebnisse[name] = "Unbekanntes Konto";
                }

                var adresse = "t/verbindungstest-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
                var inhalt = RandomNumberGenerator.GetBytes(64);
                var start = DateTime.UtcNow;
                if (!await knoten.Write(adresse, new MemoryStream(inhalt)).ConfigureAwait(false))
                {
                    ergebnis = "Schreiben abgelehnt (Anmeldung oder Adresse prüfen)";
                }
                else
                {
                    await using var gelesen = await knoten.Get(adresse).ConfigureAwait(false);
                    using var kopie = new MemoryStream();
                    if (gelesen != null) await gelesen.CopyToAsync(kopie).ConfigureAwait(false);
                    await knoten.Del(adresse).ConfigureAwait(false);
                    ergebnis = kopie.ToArray().AsSpan().SequenceEqual(inhalt)
                        ? $"OK ({(DateTime.UtcNow - start).TotalMilliseconds:0} ms)"
                        : "Gelesen ist nicht, was geschrieben wurde";
                }
            }
            catch (Exception e) when (e is IOException || e is HttpRequestException || e is InvalidOperationException ||
                                      e is ArgumentException || e is CryptographicException || e is TaskCanceledException ||
                                      e is UnauthorizedAccessException)
            {
                ergebnis = "Fehler: " + e.Message;
            }
            logger.Information($"Verbindungstest {name:=Konto}: {ergebnis:=Ergebnis}");
            return testergebnisse[name] = ergebnis;
        }

        #endregion

        #region IHostedService

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            // Im Hintergrund, damit ein langsamer Anbieter den Start (und die Verwaltung) nicht aufhält;
            // solange nicht bereit, regelmäßig neu versuchen
            wiederholen = new Timer(_ =>
            {
                if (Dateisystem == null && SchluesselVorhanden && (einstellungen.Konten?.Count ?? 1) > 0) _ = Neuaufbauen();
            }, null, Wiederholung, Wiederholung);
            _ = Task.Run(Neuaufbauen, CancellationToken.None);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            wiederholen?.Dispose();
            if (Raid != null)
            {
                try
                {
                    await Raid.SperreFreigeben().ConfigureAwait(false);
                }
                catch (IOException e)
                {
                    logger.Debug(e, $"Schreibsperre nicht freigegeben");
                }
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            wiederholen?.Dispose();
            bauen.Dispose();
        }

        #endregion
    }
}
