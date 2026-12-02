using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using tmp.dotnet.Logging.Extensions.Interpolation;

namespace WebRaid.Node.Raid
{
    /// <summary>
    /// Lokaler Zwischenspeicher für Segmente, damit oft gelesene Dateien nicht jedes Mal aus dem Netz kommen.
    /// <para>
    /// Gespeichert wird das verschlüsselte Segment, so wie es vor dem Entschlüsseln vorliegt. Der Schlüssel dazu steht
    /// nur im (verschlüsselten) Manifest; auf der Platte liegt also nie Klartext. Der Name eines Eintrags enthält die
    /// zufällige Kennung der Dateiversion, ein Eintrag wird daher nie ungültig, nur irgendwann verdrängt.
    /// </para>
    /// </summary>
    public interface ISegmentCache
    {
        /// <summary>Der gemerkte Inhalt, oder <see langword="null"/></summary>
        byte[] Lesen(string schluessel);

        /// <summary>Merkt sich <paramref name="daten"/></summary>
        void Merken(string schluessel, byte[] daten);

        /// <summary>Vergisst einen (z.B. beschädigten) Eintrag</summary>
        void Vergessen(string schluessel);
    }

    /// <summary>
    /// Kein Zwischenspeicher
    /// </summary>
    public sealed class KeinSegmentCache : ISegmentCache
    {
        /// <summary>Die einzige Instanz</summary>
        public static readonly KeinSegmentCache Instanz = new KeinSegmentCache();

        private KeinSegmentCache() { }

        /// <inheritdoc />
        public byte[] Lesen(string schluessel) => null;

        /// <inheritdoc />
        public void Merken(string schluessel, byte[] daten) { }

        /// <inheritdoc />
        public void Vergessen(string schluessel) { }
    }

    /// <summary>
    /// Zwischenspeicher in einem lokalen Ordner mit Obergrenze; verdrängt wird, was am längsten nicht gebraucht wurde
    /// </summary>
    public sealed class DateiSegmentCache : ISegmentCache
    {
        private readonly string ordner;
        private readonly long maxBytes;
        private readonly ILogger<DateiSegmentCache> logger;
        private readonly object sperre = new object();
        private readonly Dictionary<string, (long Groesse, long Zuletzt)> eintraege = new Dictionary<string, (long, long)>();
        private long belegt;
        private long zaehler;

        /// <summary>
        /// Cache in <paramref name="ordner"/> mit höchstens <paramref name="maxBytes"/> Byte
        /// </summary>
        public DateiSegmentCache(string ordner, long maxBytes, ILogger<DateiSegmentCache> logger)
        {
            this.ordner = ordner ?? throw new ArgumentNullException(nameof(ordner));
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
            if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            this.maxBytes = maxBytes;
            Directory.CreateDirectory(ordner);

            // Vorhandenes übernehmen, in der Reihenfolge der letzten Nutzung
            foreach (var datei in new DirectoryInfo(ordner).GetFiles().OrderBy(d => d.LastWriteTimeUtc))
            {
                if (datei.Name.EndsWith(".neu", StringComparison.Ordinal))
                {
                    datei.Delete();
                    continue;
                }
                eintraege[datei.Name] = (datei.Length, ++zaehler);
                belegt += datei.Length;
            }
            lock (sperre) Verdraengen();
        }

        /// <summary>Belegter Platz in Byte</summary>
        public long Belegt
        {
            get
            {
                lock (sperre) return belegt;
            }
        }

        /// <inheritdoc />
        public byte[] Lesen(string schluessel)
        {
            Pruefen(schluessel);
            lock (sperre)
            {
                if (!eintraege.TryGetValue(schluessel, out var eintrag)) return null;
                try
                {
                    var pfad = Path.Combine(ordner, schluessel);
                    var daten = File.ReadAllBytes(pfad);
                    eintraege[schluessel] = (eintrag.Groesse, ++zaehler);
                    File.SetLastWriteTimeUtc(pfad, DateTime.UtcNow);
                    return daten;
                }
                catch (IOException e)
                {
                    logger.Warning(e, $"Cache-Eintrag {schluessel} nicht lesbar");
                    Entfernen(schluessel);
                    return null;
                }
            }
        }

        /// <inheritdoc />
        public void Merken(string schluessel, byte[] daten)
        {
            Pruefen(schluessel);
            if (daten == null || daten.Length > maxBytes) return;
            lock (sperre)
            {
                try
                {
                    if (eintraege.ContainsKey(schluessel)) Entfernen(schluessel);
                    var pfad = Path.Combine(ordner, schluessel);
                    File.WriteAllBytes(pfad + ".neu", daten);
                    File.Move(pfad + ".neu", pfad, true);
                    eintraege[schluessel] = (daten.Length, ++zaehler);
                    belegt += daten.Length;
                    Verdraengen();
                }
                catch (IOException e)
                {
                    // Ein voller Datenträger o.ä. darf das Lesen und Schreiben nicht stören
                    logger.Warning(e, $"Cache-Eintrag {schluessel} nicht schreibbar");
                }
            }
        }

        /// <inheritdoc />
        public void Vergessen(string schluessel)
        {
            Pruefen(schluessel);
            lock (sperre) Entfernen(schluessel);
        }

        private void Verdraengen()
        {
            while (belegt > maxBytes && eintraege.Count > 0)
            {
                Entfernen(eintraege.MinBy(e => e.Value.Zuletzt).Key);
            }
        }

        private void Entfernen(string schluessel)
        {
            if (!eintraege.Remove(schluessel, out var eintrag)) return;
            belegt -= eintrag.Groesse;
            try
            {
                File.Delete(Path.Combine(ordner, schluessel));
            }
            catch (IOException e)
            {
                logger.Warning(e, $"Cache-Eintrag {schluessel} nicht löschbar");
            }
        }

        private static void Pruefen(string schluessel)
        {
            if (string.IsNullOrEmpty(schluessel) || schluessel.Any(z => !char.IsAsciiLetterOrDigit(z) && z != '-'))
            {
                throw new ArgumentException("Nur Buchstaben, Ziffern und '-'", nameof(schluessel));
            }
        }
    }
}
