using System;

namespace WebRaid.Node.Raid
{
    /// <summary>
    /// Eine gespeicherte Version einer Datei
    /// </summary>
    /// <param name="Version">Versionsnummer</param>
    /// <param name="Geschrieben">Wann sie geschrieben wurde</param>
    /// <param name="Laenge">Größe in Byte</param>
    /// <param name="Ersetzt">Wann sie ersetzt oder gelöscht wurde; <see langword="null"/> für die aktuelle Version</param>
    public sealed record DateiVersion(long Version, DateTimeOffset Geschrieben, long Laenge, DateTimeOffset? Ersetzt);

    /// <summary>
    /// Ergebnis von <see cref="RaidNode.Pruefen"/>
    /// </summary>
    public sealed class PruefErgebnis
    {
        /// <summary>Die Datei existiert (und ist nicht gelöscht)</summary>
        public bool Gefunden { get; set; }

        /// <summary>Jeder Knoten hatte ein passendes Teil der Metadaten (vor einer Reparatur)</summary>
        public bool ManifestVollstaendig { get; set; }

        /// <summary>Geprüfte Blöcke, über alle aufbewahrten Versionen</summary>
        public int Bloecke { get; set; }

        /// <summary>Nicht lesbare oder beschädigte Blöcke</summary>
        public int FehlendeBloecke { get; set; }

        /// <summary>Davon beschädigt (falscher Prüfwert)</summary>
        public int BeschaedigteBloecke { get; set; }

        /// <summary>Neu berechnete und wieder abgelegte Blöcke</summary>
        public int ReparierteBloecke { get; set; }

        /// <summary>Davon auf einen anderen Knoten verlegt</summary>
        public int VerlegteBloecke { get; set; }

        /// <summary>Segmente mit weniger als k lesbaren Blöcken: diese Daten sind verloren</summary>
        public int VerloreneSegmente { get; set; }

        /// <summary>Entfernte (bzw. ohne Reparatur: zu entfernende) abgelaufene Versionen</summary>
        public int AbgelaufeneVersionen { get; set; }

        /// <summary>Die Metadaten wurden neu geschrieben oder entfernt</summary>
        public bool ManifestErneuert { get; set; }

        /// <summary>Alles in Ordnung, nichts zu tun</summary>
        public bool Fehlerfrei => FehlendeBloecke == 0 && VerloreneSegmente == 0 && ManifestVollstaendig && AbgelaufeneVersionen == 0;
    }
}
