using System;
using WebRaid.VDS;

namespace WebRaid.WebDavServer
{
    /// <summary>
    /// Liefert das jeweils aktuelle Dateisystem und die Zugangseinstellungen. Über die Verwaltungsoberfläche können sich
    /// beide zur Laufzeit ändern (z.B. ein neues Konto), daher fragt der WebDAV-Zugang bei jeder Anfrage neu.
    /// </summary>
    public interface IDateisystemQuelle
    {
        /// <summary>Das Dateisystem, oder <see langword="null"/> solange WebRaid nicht bereit ist</summary>
        RaidDateisystem Dateisystem { get; }

        /// <summary>Warum <see cref="Dateisystem"/> fehlt, sonst <see langword="null"/></summary>
        string Fehler { get; }

        /// <summary>Wer zugreifen darf</summary>
        WebDavOptionen Optionen { get; }
    }

    /// <summary>
    /// Ein festes Dateisystem mit festen Einstellungen
    /// </summary>
    public sealed class FesteDateisystemQuelle : IDateisystemQuelle
    {
        /// <summary>Übernimmt <paramref name="dateisystem"/> und prüft <paramref name="optionen"/></summary>
        /// <exception cref="InvalidOperationException">Wenn ohne <see cref="WebDavOptionen.NurLokal"/> kein Zugang eingetragen ist</exception>
        public FesteDateisystemQuelle(RaidDateisystem dateisystem, WebDavOptionen optionen = null)
        {
            Dateisystem = dateisystem ?? throw new ArgumentNullException(nameof(dateisystem));
            Optionen = optionen ?? new WebDavOptionen();
            Zugangspruefung.Pruefen(Optionen);
        }

        /// <inheritdoc />
        public RaidDateisystem Dateisystem { get; }

        /// <inheritdoc />
        public string Fehler => null;

        /// <inheritdoc />
        public WebDavOptionen Optionen { get; }
    }
}
