using System;
using System.Collections.Generic;
using System.IO;
using WebRaid.Node.Raid;

namespace WebRaid.VDS
{
    /// <summary>
    /// Wie viele Daten- (k) und Paritätsblöcke (m) eine Datei bekommt; sie übersteht m Ausfälle
    /// </summary>
    public sealed record Redundanz(int DatenBloecke, int ParitaetsBloecke);

    /// <summary>Datei oder Ordner</summary>
    public enum EintragsArt
    {
        /// <summary>Eine Datei</summary>
        Datei,

        /// <summary>Ein Ordner</summary>
        Ordner
    }

    /// <summary>
    /// Ein Eintrag im <see cref="RaidDateisystem"/>
    /// </summary>
    /// <param name="Name">Name mit Endung</param>
    /// <param name="Pfad">Vollständiger Pfad, beginnt mit „/“</param>
    /// <param name="Art">Datei oder Ordner</param>
    /// <param name="Laenge">Größe in Byte (bei Ordnern 0)</param>
    /// <param name="Erstellt">Wann angelegt</param>
    /// <param name="Geaendert">Wann zuletzt geändert</param>
    /// <param name="Geloescht">Bei Einträgen im Papierkorb: wann gelöscht</param>
    public sealed record Eintrag(string Name, string Pfad, EintragsArt Art, long Laenge, DateTimeOffset Erstellt, DateTimeOffset Geaendert, DateTimeOffset? Geloescht);

    /// <summary>
    /// Ergebnis von <see cref="RaidDateisystem.AllesPruefen"/>
    /// </summary>
    public sealed class GesamtPruefung
    {
        /// <summary>Geprüfte Ordner</summary>
        public int Ordner { get; set; }

        /// <summary>Geprüfte Dateien (auch im Papierkorb)</summary>
        public int Dateien { get; set; }

        /// <summary>Geprüfte Blöcke</summary>
        public int Bloecke { get; set; }

        /// <summary>Fehlende oder beschädigte Blöcke</summary>
        public int FehlendeBloecke { get; set; }

        /// <summary>Neu abgelegte Blöcke</summary>
        public int ReparierteBloecke { get; set; }

        /// <summary>Davon auf andere Knoten verlegt</summary>
        public int VerlegteBloecke { get; set; }

        /// <summary>Entfernte abgelaufene Versionen</summary>
        public int AbgelaufeneVersionen { get; set; }

        /// <summary>Aus dem Papierkorb endgültig gelöschte Einträge</summary>
        public int EndgueltigGeloescht { get; set; }

        /// <summary>Pfade, deren Inhalt ganz oder teilweise verloren ist</summary>
        public List<string> Verloren { get; } = new List<string>();

        /// <summary>Nichts verloren, nichts fehlte</summary>
        public bool Fehlerfrei => FehlendeBloecke == 0 && Verloren.Count == 0;

        internal void Hinzufuegen(PruefErgebnis teil)
        {
            Bloecke += teil.Bloecke;
            FehlendeBloecke += teil.FehlendeBloecke;
            ReparierteBloecke += teil.ReparierteBloecke;
            VerlegteBloecke += teil.VerlegteBloecke;
            AbgelaufeneVersionen += teil.AbgelaufeneVersionen;
        }
    }

    /// <summary>So wird ein Ordner im RAID gespeichert</summary>
    internal sealed class OrdnerDaten
    {
        public int Format { get; set; } = 1;

        /// <summary><see langword="null"/>: wie der Elternordner</summary>
        public Redundanz Redundanz { get; set; }

        public List<EintragDaten> Eintraege { get; set; } = new List<EintragDaten>();

        public List<EintragDaten> Papierkorb { get; set; } = new List<EintragDaten>();
    }

    internal sealed class EintragDaten
    {
        public string Name { get; set; }
        public bool IstOrdner { get; set; }

        /// <summary>Kennung, unter der Inhalt bzw. Ordner im RAID liegt</summary>
        public string Id { get; set; }

        public long Laenge { get; set; }
        public DateTimeOffset Erstellt { get; set; }
        public DateTimeOffset Geaendert { get; set; }
        public DateTimeOffset? Geloescht { get; set; }
    }

    /// <summary>Ein geladener Ordner mit Namensverzeichnis</summary>
    internal sealed class Ordner
    {
        public Ordner(string id, OrdnerDaten daten)
        {
            Id = id;
            Daten = daten;
            foreach (var eintrag in daten.Eintraege) Eintraege[eintrag.Name] = eintrag;
        }

        public string Id { get; }
        public OrdnerDaten Daten { get; }
        public Dictionary<string, EintragDaten> Eintraege { get; } = new Dictionary<string, EintragDaten>(StringComparer.OrdinalIgnoreCase);

        public void Hinzufuegen(EintragDaten eintrag)
        {
            Eintraege.Add(eintrag.Name, eintrag);
            Daten.Eintraege.Add(eintrag);
        }

        public void Entfernen(EintragDaten eintrag)
        {
            Eintraege.Remove(eintrag.Name);
            Daten.Eintraege.Remove(eintrag);
        }
    }

    /// <summary>Zählt, wie viele Byte gelesen wurden</summary>
    internal sealed class ZaehlStream : Stream
    {
        private readonly Stream innen;

        public ZaehlStream(Stream innen) => this.innen = innen;

        public long Gelesen { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = innen.Read(buffer, offset, count);
            Gelesen += n;
            return n;
        }

        public override async System.Threading.Tasks.ValueTask<int> ReadAsync(Memory<byte> buffer, System.Threading.CancellationToken cancellationToken = default)
        {
            var n = await innen.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Gelesen += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Gelesen; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
