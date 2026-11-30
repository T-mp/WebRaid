using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WebRaid.VDS;

namespace WebRaid.WebDavServer
{
    /// <summary>
    /// Einstellungen des regelmäßigen Prüflaufs (Abschnitt <c>Pruefung</c>)
    /// </summary>
    public sealed class PruefOptionen
    {
        /// <summary>
        /// Abstand zwischen zwei Prüfläufen in Tagen (Standard 7); 0 schaltet ihn ab.
        /// Ein Prüflauf liest alle Blöcke einmal von den Knoten, kostet also Übertragungsvolumen in Höhe des belegten
        /// Platzes.
        /// </summary>
        public double IntervallTage { get; set; } = 7;

        /// <summary>Frühestens so viele Minuten nach dem Start prüfen (Standard 10), damit der Start nicht ausgebremst wird</summary>
        public double FruehestensNachMinuten { get; set; } = 10;

        /// <summary>Datei, in der der Zeitpunkt des letzten Laufs steht; leer = nicht merken</summary>
        public string ZustandsDatei { get; set; }

        /// <summary>Abstand als <see cref="TimeSpan"/></summary>
        public TimeSpan Intervall => TimeSpan.FromDays(Math.Max(0, IntervallTage));

        /// <summary>Wartezeit nach dem Start als <see cref="TimeSpan"/></summary>
        public TimeSpan FruehestensNach => TimeSpan.FromMinutes(Math.Max(0, FruehestensNachMinuten));
    }

    /// <summary>
    /// Prüft im Hintergrund regelmäßig das ganze Dateisystem (<see cref="RaidDateisystem.AllesPruefen"/>): fehlende oder
    /// beschädigte Blöcke werden neu berechnet, abgelaufene Versionen und alte Einträge im Papierkorb entfernt.
    /// Der Zeitpunkt des letzten Laufs wird gemerkt, damit ein Neustart den Plan nicht verschiebt.
    /// </summary>
    public sealed class Pruefdienst : BackgroundService
    {
        private readonly IDateisystemQuelle quelle;
        private readonly PruefOptionen optionen;
        private readonly TimeProvider zeit;
        private readonly ILogger<Pruefdienst> logger;

        /// <summary>Prüfdienst über das jeweils aktuelle Dateisystem aus <paramref name="quelle"/></summary>
        public Pruefdienst(IDateisystemQuelle quelle, PruefOptionen optionen, ILogger<Pruefdienst> logger, TimeProvider zeit = null)
        {
            this.quelle = quelle ?? throw new ArgumentNullException(nameof(quelle));
            this.optionen = optionen ?? new PruefOptionen();
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
            this.zeit = zeit ?? TimeProvider.System;
        }

        /// <summary>Zeitpunkt des letzten vollständigen Laufs, falls bekannt</summary>
        public DateTimeOffset? LetzterLauf { get; private set; }

        /// <summary>Gerade läuft ein Prüflauf</summary>
        public bool Laeuft => laeuft == 1;

        private int laeuft;

        /// <summary>Ergebnis des letzten Laufs seit dem Start</summary>
        public GesamtPruefung LetztesErgebnis { get; private set; }

        /// <inheritdoc />
        protected override async Task ExecuteAsync(CancellationToken stoppen)
        {
            if (optionen.Intervall <= TimeSpan.Zero)
            {
                logger.LogInformation("Regelmäßiger Prüflauf ist abgeschaltet");
                return;
            }

            LetzterLauf = ZustandLesen();
            var start = zeit.GetUtcNow();
            while (!stoppen.IsCancellationRequested)
            {
                var warten = Wartezeit(LetzterLauf, start, zeit.GetUtcNow(), optionen.Intervall, optionen.FruehestensNach);
                logger.LogInformation("Nächster Prüflauf in {Wartezeit}", warten);
                try
                {
                    await Task.Delay(warten, zeit, stoppen).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                await EinmalPruefen().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Prüft und repariert einmal alles und merkt sich den Zeitpunkt. Fehler werden protokolliert, nicht geworfen,
        /// damit der Dienst weiterläuft (z.B. wenn gerade zu viele Knoten nicht erreichbar sind).
        /// </summary>
        public async Task<GesamtPruefung> EinmalPruefen()
        {
            var fs = quelle.Dateisystem;
            if (fs == null)
            {
                logger.LogWarning("Prüflauf übersprungen, WebRaid ist nicht bereit: {Fehler}", quelle.Fehler);
                return null;
            }

            if (Interlocked.Exchange(ref laeuft, 1) == 1)
            {
                logger.LogInformation("Prüflauf läuft bereits");
                return null;
            }
            logger.LogInformation("Prüflauf beginnt");
            try
            {
                var ergebnis = await fs.AllesPruefen(reparieren: true).ConfigureAwait(false);
                LetztesErgebnis = ergebnis;
                LetzterLauf = zeit.GetUtcNow();
                ZustandSchreiben(LetzterLauf.Value);

                var text = "Prüflauf fertig: {Ordner} Ordner, {Dateien} Dateien, {Bloecke} Blöcke; {Fehlend} fehlten, " +
                           "{Repariert} neu abgelegt ({Verlegt} verlegt), {Abgelaufen} alte Versionen und {Endgueltig} Papierkorb-Einträge entfernt";
                var werte = new object[]
                {
                    ergebnis.Ordner, ergebnis.Dateien, ergebnis.Bloecke, ergebnis.FehlendeBloecke, ergebnis.ReparierteBloecke,
                    ergebnis.VerlegteBloecke, ergebnis.AbgelaufeneVersionen, ergebnis.EndgueltigGeloescht
                };
                if (ergebnis.Fehlerfrei) logger.LogInformation(text, werte);
                else logger.LogWarning(text, werte);
                foreach (var pfad in ergebnis.Verloren)
                {
                    logger.LogError("Verloren (nicht genug Blöcke erreichbar): {Pfad}", pfad);
                }
                return ergebnis;
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
            {
                logger.LogError(e, "Prüflauf abgebrochen");
                return null;
            }
            finally
            {
                Interlocked.Exchange(ref laeuft, 0);
            }
        }

        /// <summary>
        /// Wie lange bis zum nächsten Lauf: ein Intervall nach dem letzten Lauf, aber nicht früher als
        /// <paramref name="fruehestens"/> nach dem Start
        /// </summary>
        internal static TimeSpan Wartezeit(DateTimeOffset? letzter, DateTimeOffset start, DateTimeOffset jetzt, TimeSpan intervall, TimeSpan fruehestens)
        {
            var faellig = letzter.HasValue ? letzter.Value + intervall : start;
            var frueheste = start + fruehestens;
            if (faellig < frueheste) faellig = frueheste;
            var warten = faellig - jetzt;
            return warten < TimeSpan.Zero ? TimeSpan.Zero : warten;
        }

        private DateTimeOffset? ZustandLesen()
        {
            if (string.IsNullOrWhiteSpace(optionen.ZustandsDatei) || !File.Exists(optionen.ZustandsDatei)) return null;
            try
            {
                var text = File.ReadAllText(optionen.ZustandsDatei).Trim();
                return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var wert) ? wert : null;
            }
            catch (IOException e)
            {
                logger.LogWarning(e, "Zeitpunkt des letzten Prüflaufs nicht lesbar");
                return null;
            }
        }

        private void ZustandSchreiben(DateTimeOffset wann)
        {
            if (string.IsNullOrWhiteSpace(optionen.ZustandsDatei)) return;
            try
            {
                var ordner = Path.GetDirectoryName(optionen.ZustandsDatei);
                if (!string.IsNullOrEmpty(ordner)) Directory.CreateDirectory(ordner);
                File.WriteAllText(optionen.ZustandsDatei, wann.ToString("O", CultureInfo.InvariantCulture));
            }
            catch (IOException e)
            {
                logger.LogWarning(e, "Zeitpunkt des Prüflaufs nicht speicherbar");
            }
        }
    }
}
