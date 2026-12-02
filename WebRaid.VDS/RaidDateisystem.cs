using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WebRaid.Node.Raid;
using tmp.dotnet.Logging.Extensions.Interpolation;

namespace WebRaid.VDS
{
    /// <summary>
    /// Ein Dateisystem aus Ordnern und Dateien auf einem <see cref="RaidNode"/>.
    /// <para>
    /// Jeder Ordner ist eine eigene, kleine Datei im RAID („d/…“) mit den Einträgen darin; jede Datei liegt unter
    /// einer zufälligen Kennung („f/…“). Umbenennen und Verschieben ändert daher nur Ordner, nie Dateiinhalte.
    /// Ordner werden so redundant wie möglich gespeichert (zwei beliebige Ausfallgruppen genügen), Dateien mit der
    /// Redundanz ihres nächsten Ordners, für den eine eingestellt ist.
    /// </para>
    /// <para>
    /// Gelöschtes wandert in den Papierkorb seines Ordners und bleibt so lange wiederherstellbar, wie das RAID
    /// alte Versionen aufbewahrt. Pfade sind mit „/“ (oder „\“) getrennt, Groß-/Kleinschreibung zählt beim Vergleich nicht.
    /// </para>
    /// </summary>
    public sealed class RaidDateisystem
    {
        private const string WurzelId = "wurzel";

        private readonly RaidNode raid;
        private readonly ILogger<RaidDateisystem> logger;
        private readonly TimeProvider zeit;
        private readonly SemaphoreSlim sperre = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, Ordner> geladen = new Dictionary<string, Ordner>();

        /// <summary>
        /// Dateisystem auf <paramref name="raid"/>
        /// </summary>
        /// <param name="raid">Der Speicher</param>
        /// <param name="logger">Logger</param>
        /// <param name="zeit">Uhr, austauschbar für Tests</param>
        public RaidDateisystem(RaidNode raid, ILogger<RaidDateisystem> logger, TimeProvider zeit = null)
        {
            this.raid = raid ?? throw new ArgumentNullException(nameof(raid));
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
            this.zeit = zeit ?? TimeProvider.System;
        }

        #region Lesen

        /// <summary>
        /// Beschreibung von <paramref name="pfad"/>, oder <see langword="null"/>, wenn es ihn nicht gibt
        /// </summary>
        public async Task<Eintrag> Info(string pfad)
        {
            var teile = Zerlegen(pfad);
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                if (teile.Length == 0) return new Eintrag(string.Empty, "/", EintragsArt.Ordner, 0, default, default, null);
                var ort = await Aufloesen(teile, false).ConfigureAwait(false);
                return ort?.Eintrag == null ? null : Beschreiben(ort.Value.Eintrag, teile);
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>
        /// Inhalt des Ordners <paramref name="pfad"/>
        /// </summary>
        /// <exception cref="DirectoryNotFoundException">Wenn es den Ordner nicht gibt</exception>
        public async Task<IReadOnlyList<Eintrag>> Auflisten(string pfad)
        {
            var teile = Zerlegen(pfad);
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var ordner = await OrdnerFinden(teile).ConfigureAwait(false);
                return ordner.Eintraege.Values.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(e => Beschreiben(e, teile.Append(e.Name).ToArray())).ToList();
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>
        /// Öffnet die Datei <paramref name="pfad"/> zum Lesen; die Daten werden erst beim Lesen geholt, Springen ist möglich
        /// </summary>
        /// <exception cref="FileNotFoundException">Wenn es die Datei nicht gibt</exception>
        public async Task<Stream> Lesen(string pfad)
        {
            var id = await DateiId(pfad).ConfigureAwait(false);
            return await raid.Oeffnen(DateiAdresse(id)).ConfigureAwait(false)
                   ?? throw new IOException($"Der Inhalt von '{pfad}' fehlt im RAID");
        }

        #endregion

        #region Ändern

        /// <summary>
        /// Legt den Ordner <paramref name="pfad"/> samt fehlender Elternordner an; einen vorhandenen lässt es in Ruhe
        /// </summary>
        /// <exception cref="IOException">Wenn unterwegs eine Datei im Weg ist</exception>
        public async Task OrdnerAnlegen(string pfad)
        {
            var teile = Zerlegen(pfad);
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var ordner = await OrdnerLaden(WurzelId).ConfigureAwait(false);
                for (var i = 0; i < teile.Length; i++)
                {
                    if (ordner.Eintraege.TryGetValue(teile[i], out var eintrag))
                    {
                        if (!eintrag.IstOrdner) throw new IOException($"'{Verbinden(teile.Take(i + 1))}' ist eine Datei");
                        ordner = await OrdnerLaden(eintrag.Id).ConfigureAwait(false);
                        continue;
                    }

                    // Erst den neuen Ordner speichern, dann eintragen: ein Absturz hinterlässt nie einen Verweis ins Leere
                    var jetzt = zeit.GetUtcNow();
                    var neu = new Ordner(NeueId(), new OrdnerDaten());
                    await Speichern(neu).ConfigureAwait(false);
                    ordner.Hinzufuegen(new EintragDaten { Name = teile[i], IstOrdner = true, Id = neu.Id, Erstellt = jetzt, Geaendert = jetzt });
                    await Speichern(ordner).ConfigureAwait(false);
                    ordner = neu;
                }
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>
        /// Schreibt die Datei <paramref name="pfad"/> neu oder ersetzt ihren Inhalt (die alte Version wird vom RAID aufbewahrt)
        /// </summary>
        /// <exception cref="DirectoryNotFoundException">Wenn der Elternordner fehlt</exception>
        /// <exception cref="IOException">Wenn <paramref name="pfad"/> ein Ordner ist oder das RAID nicht schreiben kann</exception>
        public async Task Schreiben(string pfad, Stream inhalt)
        {
            if (inhalt == null) throw new ArgumentNullException(nameof(inhalt));
            var teile = Zerlegen(pfad);
            if (teile.Length == 0) throw new IOException("Die Wurzel ist ein Ordner");

            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var (eltern, eintrag, redundanz) = await Aufloesen(teile, true).ConfigureAwait(false) ?? throw new DirectoryNotFoundException(ElternFehlt(teile));
                if (eintrag?.IstOrdner == true) throw new IOException($"'{Verbinden(teile)}' ist ein Ordner");

                var jetzt = zeit.GetUtcNow();
                // Gleiche Kennung beim Überschreiben: so bleiben die alten Versionen der Datei zugeordnet
                var neu = eintrag == null;
                eintrag ??= new EintragDaten { Name = teile[^1], Id = NeueId(), Erstellt = jetzt };

                var zaehler = new ZaehlStream(inhalt);
                var r = redundanz ?? new Redundanz(raid.DatenBloecke, raid.ParitaetsBloecke);
                if (!await raid.Write(DateiAdresse(eintrag.Id), zaehler, r.DatenBloecke, r.ParitaetsBloecke).ConfigureAwait(false))
                {
                    throw new IOException($"'{Verbinden(teile)}' ließ sich nicht auf genügend Knoten schreiben");
                }

                eintrag.Laenge = zaehler.Gelesen;
                eintrag.Geaendert = jetzt;
                if (neu) eltern.Hinzufuegen(eintrag);
                await Speichern(eltern).ConfigureAwait(false);
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>
        /// Löscht eine Datei oder einen Ordner. Solange das RAID alte Versionen aufbewahrt, landet es im Papierkorb.
        /// </summary>
        /// <exception cref="FileNotFoundException">Wenn es <paramref name="pfad"/> nicht gibt</exception>
        /// <exception cref="IOException">Bei der Wurzel oder einem nicht leeren Ordner ohne <paramref name="rekursiv"/></exception>
        public async Task Loeschen(string pfad, bool rekursiv = false)
        {
            var teile = Zerlegen(pfad);
            if (teile.Length == 0) throw new IOException("Die Wurzel lässt sich nicht löschen");

            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var (eltern, eintrag, _) = await Aufloesen(teile, false).ConfigureAwait(false) ?? default;
                if (eintrag == null) throw new FileNotFoundException($"'{Verbinden(teile)}' gibt es nicht", Verbinden(teile));
                if (eintrag.IstOrdner && !rekursiv && (await OrdnerLaden(eintrag.Id).ConfigureAwait(false)).Eintraege.Count > 0)
                {
                    throw new IOException($"Der Ordner '{Verbinden(teile)}' ist nicht leer");
                }

                eltern.Entfernen(eintrag);
                if (raid.Aufbewahrung > TimeSpan.Zero)
                {
                    eintrag.Geloescht = zeit.GetUtcNow();
                    eltern.Daten.Papierkorb.Add(eintrag);
                    await Speichern(eltern).ConfigureAwait(false);
                    return;
                }

                // Erst austragen, dann löschen: ein Absturz hinterlässt höchstens verwaiste Daten
                await Speichern(eltern).ConfigureAwait(false);
                await EndgueltigEntfernen(eintrag).ConfigureAwait(false);
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>
        /// Benennt um oder verschiebt, auch in einen anderen Ordner. Die Inhalte bleiben, wo sie sind.
        /// </summary>
        /// <exception cref="FileNotFoundException">Wenn es <paramref name="von"/> nicht gibt</exception>
        /// <exception cref="DirectoryNotFoundException">Wenn der Zielordner fehlt</exception>
        /// <exception cref="IOException">Wenn das Ziel belegt ist (ohne <paramref name="ueberschreiben"/>, bei Ordnern immer) oder ein Ordner in sich selbst wandern soll</exception>
        public async Task Verschieben(string von, string nach, bool ueberschreiben = false)
        {
            var quelle = Zerlegen(von);
            var ziel = Zerlegen(nach);
            if (quelle.Length == 0 || ziel.Length == 0) throw new IOException("Die Wurzel lässt sich nicht verschieben");

            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var (quellOrdner, eintrag, _) = await Aufloesen(quelle, false).ConfigureAwait(false) ?? default;
                if (eintrag == null) throw new FileNotFoundException($"'{Verbinden(quelle)}' gibt es nicht", Verbinden(quelle));
                if (eintrag.IstOrdner && ziel.Length > quelle.Length && ziel.Take(quelle.Length).SequenceEqual(quelle, StringComparer.OrdinalIgnoreCase))
                {
                    throw new IOException($"'{Verbinden(quelle)}' lässt sich nicht in sich selbst verschieben");
                }

                var (zielOrdner, vorhanden, _) = await Aufloesen(ziel, false).ConfigureAwait(false) ?? throw new DirectoryNotFoundException(ElternFehlt(ziel));
                if (vorhanden == eintrag)
                {
                    // Nur andere Schreibweise, z.B. „datei.txt“ → „Datei.txt“
                    eintrag.Name = ziel[^1];
                    await Speichern(zielOrdner).ConfigureAwait(false);
                    return;
                }
                if (vorhanden != null)
                {
                    if (!ueberschreiben || vorhanden.IstOrdner || eintrag.IstOrdner) throw new IOException($"'{Verbinden(ziel)}' gibt es schon");
                    zielOrdner.Entfernen(vorhanden);
                    if (raid.Aufbewahrung > TimeSpan.Zero)
                    {
                        vorhanden.Geloescht = zeit.GetUtcNow();
                        zielOrdner.Daten.Papierkorb.Add(vorhanden);
                    }
                }

                // Erst im Ziel eintragen, dann in der Quelle austragen: ein Absturz verliert nichts
                quellOrdner.Entfernen(eintrag);
                eintrag.Name = ziel[^1];
                eintrag.Geaendert = zeit.GetUtcNow();
                zielOrdner.Hinzufuegen(eintrag);
                await Speichern(zielOrdner).ConfigureAwait(false);
                if (quellOrdner != zielOrdner) await Speichern(quellOrdner).ConfigureAwait(false);
                if (vorhanden != null && raid.Aufbewahrung <= TimeSpan.Zero) await EndgueltigEntfernen(vorhanden).ConfigureAwait(false);
            }
            finally
            {
                sperre.Release();
            }
        }

        #endregion

        #region Redundanz

        /// <summary>
        /// Stellt die Redundanz für neue und überschriebene Dateien in diesem Ordner und allen Unterordnern ein,
        /// soweit dort keine eigene eingestellt ist
        /// </summary>
        /// <param name="pfad">Ordner</param>
        /// <param name="redundanz">k und m, oder <see langword="null"/>, um wieder die des Elternordners zu nutzen</param>
        /// <exception cref="ArgumentException">Wenn k + m mehr Ausfallgruppen verlangt, als das RAID hat</exception>
        public async Task RedundanzSetzen(string pfad, Redundanz redundanz)
        {
            if (redundanz != null)
            {
                if (redundanz.DatenBloecke < 1 || redundanz.ParitaetsBloecke < 0) throw new ArgumentOutOfRangeException(nameof(redundanz), "k ≥ 1 und m ≥ 0");
                if (redundanz.DatenBloecke + redundanz.ParitaetsBloecke > raid.AnzahlAusfallgruppen)
                {
                    throw new ArgumentException($"k + m = {redundanz.DatenBloecke + redundanz.ParitaetsBloecke}, das RAID hat nur {raid.AnzahlAusfallgruppen} Ausfallgruppen", nameof(redundanz));
                }
            }

            var teile = Zerlegen(pfad);
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var ordner = await OrdnerFinden(teile).ConfigureAwait(false);
                ordner.Daten.Redundanz = redundanz;
                await Speichern(ordner).ConfigureAwait(false);
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>
        /// Die Redundanz, mit der eine Datei unter <paramref name="pfad"/> geschrieben würde
        /// </summary>
        public async Task<Redundanz> WirksameRedundanz(string pfad)
        {
            var teile = Zerlegen(pfad);
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                Redundanz redundanz;
                if (teile.Length == 0)
                {
                    redundanz = (await OrdnerLaden(WurzelId).ConfigureAwait(false)).Daten.Redundanz;
                }
                else
                {
                    var ort = await Aufloesen(teile, true).ConfigureAwait(false) ?? throw new DirectoryNotFoundException(ElternFehlt(teile));
                    redundanz = ort.Eintrag?.IstOrdner == true
                        ? (await OrdnerLaden(ort.Eintrag.Id).ConfigureAwait(false)).Daten.Redundanz ?? ort.Redundanz
                        : ort.Redundanz;
                }
                return redundanz ?? new Redundanz(raid.DatenBloecke, raid.ParitaetsBloecke);
            }
            finally
            {
                sperre.Release();
            }
        }

        #endregion

        #region Versionen und Papierkorb

        /// <summary>Die gespeicherten Versionen der Datei, neueste zuerst</summary>
        /// <exception cref="FileNotFoundException">Wenn es die Datei nicht gibt</exception>
        public async Task<IReadOnlyList<DateiVersion>> Versionen(string pfad) =>
            await raid.Versionen(DateiAdresse(await DateiId(pfad).ConfigureAwait(false))).ConfigureAwait(false);

        /// <summary>Liest eine ältere Version, oder <see langword="null"/>, wenn es sie nicht (mehr) gibt</summary>
        /// <exception cref="FileNotFoundException">Wenn es die Datei nicht gibt</exception>
        public async Task<Stream> Lesen(string pfad, long version) =>
            await raid.Get(DateiAdresse(await DateiId(pfad).ConfigureAwait(false)), version).ConfigureAwait(false);

        /// <summary>
        /// Macht eine ältere Version wieder zur aktuellen
        /// </summary>
        /// <returns><see langword="false"/>, wenn es die Version nicht (mehr) gibt</returns>
        public async Task<bool> VersionWiederherstellen(string pfad, long version)
        {
            var teile = Zerlegen(pfad);
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var (eltern, eintrag, _) = await Aufloesen(teile, false).ConfigureAwait(false) ?? default;
                if (eintrag == null || eintrag.IstOrdner) throw new FileNotFoundException($"Die Datei '{Verbinden(teile)}' gibt es nicht", Verbinden(teile));
                if (!await raid.Wiederherstellen(DateiAdresse(eintrag.Id), version).ConfigureAwait(false)) return false;

                eintrag.Laenge = (await raid.Versionen(DateiAdresse(eintrag.Id)).ConfigureAwait(false))[0].Laenge;
                eintrag.Geaendert = zeit.GetUtcNow();
                await Speichern(eltern).ConfigureAwait(false);
                return true;
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>Gelöschte Einträge im Ordner <paramref name="pfad"/>, die sich noch wiederherstellen lassen</summary>
        /// <exception cref="DirectoryNotFoundException">Wenn es den Ordner nicht gibt</exception>
        public async Task<IReadOnlyList<Eintrag>> Papierkorb(string pfad)
        {
            var teile = Zerlegen(pfad);
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var ordner = await OrdnerFinden(teile).ConfigureAwait(false);
                var jetzt = zeit.GetUtcNow();
                return ordner.Daten.Papierkorb.Where(e => !Abgelaufen(e, jetzt))
                    .OrderByDescending(e => e.Geloescht)
                    .Select(e => Beschreiben(e, teile.Append(e.Name).ToArray())).ToList();
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>
        /// Holt den zuletzt gelöschten Eintrag namens <paramref name="pfad"/> aus dem Papierkorb seines Ordners zurück
        /// </summary>
        /// <exception cref="FileNotFoundException">Wenn nichts Passendes im Papierkorb liegt</exception>
        /// <exception cref="IOException">Wenn der Name inzwischen wieder belegt ist</exception>
        public async Task Wiederherstellen(string pfad)
        {
            var teile = Zerlegen(pfad);
            if (teile.Length == 0) throw new IOException("Die Wurzel liegt nie im Papierkorb");

            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var (eltern, vorhanden, _) = await Aufloesen(teile, false).ConfigureAwait(false) ?? throw new DirectoryNotFoundException(ElternFehlt(teile));
                var jetzt = zeit.GetUtcNow();
                var eintrag = eltern.Daten.Papierkorb
                    .Where(e => string.Equals(e.Name, teile[^1], StringComparison.OrdinalIgnoreCase) && !Abgelaufen(e, jetzt))
                    .OrderByDescending(e => e.Geloescht).FirstOrDefault()
                    ?? throw new FileNotFoundException($"'{Verbinden(teile)}' liegt nicht im Papierkorb", Verbinden(teile));
                if (vorhanden != null) throw new IOException($"'{Verbinden(teile)}' gibt es inzwischen wieder");

                eltern.Daten.Papierkorb.Remove(eintrag);
                eintrag.Geloescht = null;
                eltern.Hinzufuegen(eintrag);
                await Speichern(eltern).ConfigureAwait(false);
            }
            finally
            {
                sperre.Release();
            }
        }

        private bool Abgelaufen(EintragDaten eintrag, DateTimeOffset jetzt) =>
            eintrag.Geloescht == null || eintrag.Geloescht.Value + raid.Aufbewahrung <= jetzt;

        #endregion

        #region Prüflauf

        /// <summary>
        /// Prüft (und repariert) alle Ordner und Dateien samt Papierkorb und aufbewahrter Versionen,
        /// leert abgelaufene Papierkörbe endgültig
        /// </summary>
        /// <param name="reparieren"><see langword="false"/>: nur prüfen, nichts schreiben</param>
        public async Task<GesamtPruefung> AllesPruefen(bool reparieren = true)
        {
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var ergebnis = new GesamtPruefung();
                await OrdnerPruefen(WurzelId, "/", reparieren, ergebnis).ConfigureAwait(false);
                return ergebnis;
            }
            finally
            {
                sperre.Release();
            }
        }

        private async Task OrdnerPruefen(string id, string pfad, bool reparieren, GesamtPruefung ergebnis)
        {
            ergebnis.Ordner++;
            ergebnis.Hinzufuegen(await raid.Pruefen(OrdnerAdresse(id), reparieren).ConfigureAwait(false));

            Ordner ordner;
            try
            {
                ordner = await OrdnerLaden(id).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is JsonException)
            {
                logger.Error(e, $"Ordner '{pfad}' ist nicht lesbar");
                ergebnis.Verloren.Add(pfad);
                return;
            }

            var jetzt = zeit.GetUtcNow();
            var abgelaufen = reparieren ? ordner.Daten.Papierkorb.Where(e => Abgelaufen(e, jetzt)).ToList() : new List<EintragDaten>();
            foreach (var eintrag in ordner.Eintraege.Values.Concat(ordner.Daten.Papierkorb.Except(abgelaufen)).ToList())
            {
                var unterpfad = pfad.TrimEnd('/') + "/" + eintrag.Name;
                if (eintrag.IstOrdner)
                {
                    await OrdnerPruefen(eintrag.Id, unterpfad, reparieren, ergebnis).ConfigureAwait(false);
                    continue;
                }

                ergebnis.Dateien++;
                var datei = await raid.Pruefen(DateiAdresse(eintrag.Id), reparieren).ConfigureAwait(false);
                ergebnis.Hinzufuegen(datei);
                if (!datei.Gefunden || datei.VerloreneSegmente > 0) ergebnis.Verloren.Add(unterpfad);
            }

            if (abgelaufen.Count == 0) return;
            ordner.Daten.Papierkorb.RemoveAll(abgelaufen.Contains);
            await Speichern(ordner).ConfigureAwait(false);
            foreach (var eintrag in abgelaufen) await EndgueltigEntfernen(eintrag).ConfigureAwait(false);
            ergebnis.EndgueltigGeloescht += abgelaufen.Count;
        }

        #endregion

        #region Intern

        private async Task<string> DateiId(string pfad)
        {
            var teile = Zerlegen(pfad);
            await sperre.WaitAsync().ConfigureAwait(false);
            try
            {
                var ort = teile.Length == 0 ? null : await Aufloesen(teile, false).ConfigureAwait(false);
                var eintrag = ort?.Eintrag;
                if (eintrag == null || eintrag.IstOrdner) throw new FileNotFoundException($"Die Datei '{Verbinden(teile)}' gibt es nicht", Verbinden(teile));
                return eintrag.Id;
            }
            finally
            {
                sperre.Release();
            }
        }

        /// <summary>
        /// Geht <paramref name="teile"/> bis zum Elternordner entlang
        /// </summary>
        /// <param name="teile">Mindestens ein Teil</param>
        /// <param name="redundanzSammeln">Auch die wirksame Redundanz ermitteln</param>
        /// <returns>Elternordner, Eintrag (oder <see langword="null"/>) und Redundanz; <see langword="null"/>, wenn der Elternordner fehlt</returns>
        private async Task<(Ordner Eltern, EintragDaten Eintrag, Redundanz Redundanz)?> Aufloesen(string[] teile, bool redundanzSammeln)
        {
            var ordner = await OrdnerLaden(WurzelId).ConfigureAwait(false);
            var redundanz = ordner.Daten.Redundanz;
            for (var i = 0; i < teile.Length - 1; i++)
            {
                if (!ordner.Eintraege.TryGetValue(teile[i], out var eintrag) || !eintrag.IstOrdner) return null;
                ordner = await OrdnerLaden(eintrag.Id).ConfigureAwait(false);
                if (redundanzSammeln) redundanz = ordner.Daten.Redundanz ?? redundanz;
            }
            ordner.Eintraege.TryGetValue(teile[^1], out var ziel);
            return (ordner, ziel, redundanz);
        }

        private async Task<Ordner> OrdnerFinden(string[] teile)
        {
            if (teile.Length == 0) return await OrdnerLaden(WurzelId).ConfigureAwait(false);
            var ort = await Aufloesen(teile, false).ConfigureAwait(false);
            if (ort?.Eintrag == null || !ort.Value.Eintrag.IstOrdner) throw new DirectoryNotFoundException($"Den Ordner '{Verbinden(teile)}' gibt es nicht");
            return await OrdnerLaden(ort.Value.Eintrag.Id).ConfigureAwait(false);
        }

        private async Task<Ordner> OrdnerLaden(string id)
        {
            if (geladen.TryGetValue(id, out var ordner)) return ordner;

            using var stream = await raid.Get(OrdnerAdresse(id)).ConfigureAwait(false);
            if (stream == null)
            {
                if (id != WurzelId) throw new IOException($"Ein Ordner ({id}) fehlt im RAID");
                ordner = new Ordner(id, new OrdnerDaten());
            }
            else
            {
                ordner = new Ordner(id, await JsonSerializer.DeserializeAsync<OrdnerDaten>(stream).ConfigureAwait(false));
            }
            geladen[id] = ordner;
            return ordner;
        }

        private async Task Speichern(Ordner ordner)
        {
            // Ordner sind klein und tragen alles darunter: so redundant wie möglich, wie die Manifeste
            var gruppen = raid.AnzahlAusfallgruppen;
            var k = Math.Min(2, gruppen);
            var json = JsonSerializer.SerializeToUtf8Bytes(ordner.Daten);
            if (!await raid.Write(OrdnerAdresse(ordner.Id), new MemoryStream(json, false), k, gruppen - k).ConfigureAwait(false))
            {
                geladen.Remove(ordner.Id);
                throw new IOException("Ein Ordner ließ sich nicht auf genügend Knoten schreiben");
            }
            geladen[ordner.Id] = ordner;
        }

        private async Task EndgueltigEntfernen(EintragDaten eintrag)
        {
            if (!eintrag.IstOrdner)
            {
                await raid.Del(DateiAdresse(eintrag.Id), false).ConfigureAwait(false);
                return;
            }

            Ordner ordner;
            try
            {
                ordner = await OrdnerLaden(eintrag.Id).ConfigureAwait(false);
            }
            catch (IOException e)
            {
                logger.Warning(e, $"Ordner {eintrag.Id} war schon weg");
                return;
            }
            foreach (var kind in ordner.Eintraege.Values.Concat(ordner.Daten.Papierkorb).ToList())
            {
                await EndgueltigEntfernen(kind).ConfigureAwait(false);
            }
            await raid.Del(OrdnerAdresse(eintrag.Id), false).ConfigureAwait(false);
            geladen.Remove(eintrag.Id);
        }

        private static Eintrag Beschreiben(EintragDaten e, string[] teile) =>
            new Eintrag(e.Name, Verbinden(teile), e.IstOrdner ? EintragsArt.Ordner : EintragsArt.Datei, e.Laenge, e.Erstellt, e.Geaendert, e.Geloescht);

        private static string OrdnerAdresse(string id) => "d/" + id;
        private static string DateiAdresse(string id) => "f/" + id;
        private static string NeueId() => Guid.NewGuid().ToString("N");
        private static string Verbinden(IEnumerable<string> teile) => "/" + string.Join("/", teile);
        private static string ElternFehlt(string[] teile) => $"Den Ordner '{Verbinden(teile.Take(teile.Length - 1))}' gibt es nicht";

        /// <summary>Zerlegt einen Pfad und prüft die Namen</summary>
        internal static string[] Zerlegen(string pfad)
        {
            if (pfad == null) throw new ArgumentNullException(nameof(pfad));
            var teile = pfad.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var teil in teile)
            {
                if (teil == "." || teil == ".." || teil.Any(char.IsControl))
                {
                    throw new ArgumentException($"Ungültiger Name '{teil}' in '{pfad}'", nameof(pfad));
                }
            }
            return teile;
        }

        #endregion
    }
}
