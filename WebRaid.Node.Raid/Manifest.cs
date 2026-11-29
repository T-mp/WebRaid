using System;
using System.Collections.Generic;

namespace WebRaid.Node.Raid
{
    /// <summary>
    /// Beschreibt eine gespeicherte Datei: Schlüssel, Aufteilung und Ablageort aller Blöcke.
    /// Wird selbst verschlüsselt und auf allen Knoten verteilt abgelegt.
    /// </summary>
    internal sealed class Manifest
    {
        public int Format { get; set; } = 1;

        /// <summary>Wird bei jedem Schreiben hochgezählt (Grundlage für den Rollback-Schutz)</summary>
        public long Version { get; set; }

        /// <summary>Länge des Klartexts in Byte</summary>
        public long Laenge { get; set; }

        public int DatenBloecke { get; set; }
        public int ParitaetsBloecke { get; set; }

        /// <summary>Schlüssel nur für diese Version der Datei</summary>
        public byte[] Schluessel { get; set; }

        /// <summary>Zufällige Kennung dieser Version, aus der die Blockadressen abgeleitet werden</summary>
        public byte[] Kennung { get; set; }

        public List<Segment> Segmente { get; set; } = new List<Segment>();

        /// <summary>Wann diese Version geschrieben wurde</summary>
        public DateTimeOffset Geschrieben { get; set; }

        /// <summary>Bei aufbewahrten Versionen: wann sie ersetzt oder gelöscht wurde</summary>
        public DateTimeOffset? Ersetzt { get; set; }

        /// <summary>
        /// Die Datei ist gelöscht; das Manifest bleibt nur, um <see cref="Altversionen"/> aufzubewahren.
        /// Ohne eigenen Inhalt (keine Segmente, kein Schlüssel).
        /// </summary>
        public bool Geloescht { get; set; }

        /// <summary>Frühere Versionen, die noch aufbewahrt werden (neueste zuerst), jeweils ohne eigene Altversionen</summary>
        public List<Manifest> Altversionen { get; set; } = new List<Manifest>();

        /// <summary>Diese Version ohne Altversionen, als Eintrag für <see cref="Altversionen"/></summary>
        public Manifest AlsAltversion(DateTimeOffset ersetzt) => new Manifest
        {
            Format = Format,
            Version = Version,
            Laenge = Laenge,
            DatenBloecke = DatenBloecke,
            ParitaetsBloecke = ParitaetsBloecke,
            Schluessel = Schluessel,
            Kennung = Kennung,
            Segmente = Segmente,
            Geschrieben = Geschrieben,
            Ersetzt = ersetzt
        };
    }

    internal sealed class Segment
    {
        /// <summary>Länge des verschlüsselten Segments (Klartext + 16 Byte Prüfwert)</summary>
        public int Laenge { get; set; }

        /// <summary>Je Block der Knoten und der SHA-256-Wert; <see langword="null"/>, wenn das Schreiben fehlschlug</summary>
        public List<Block> Bloecke { get; set; } = new List<Block>();
    }

    internal sealed class Block
    {
        public string Knoten { get; set; }
        public byte[] Hash { get; set; }
    }
}
