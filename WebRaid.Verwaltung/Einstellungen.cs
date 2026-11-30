using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using WebRaid.Node.Raid;
using WebRaid.WebDavServer;

namespace WebRaid.Verwaltung
{
    /// <summary>
    /// Was über die Verwaltungsoberfläche eingestellt wird. Jeder Teil, der hier fehlt (<see langword="null"/>), kommt
    /// weiter aus der <c>appsettings.json</c>; so laufen bestehende Einrichtungen unverändert weiter.
    /// Technisches (Adressen, HTTPS-Zertifikat, Datenordner, Schutz des Schlüssels) bleibt in der <c>appsettings.json</c>.
    /// </summary>
    public sealed class Einstellungen
    {
        /// <summary>Die Speicherkonten</summary>
        public List<Konto> Konten { get; set; }

        /// <summary>Name und Redundanz des RAIDs</summary>
        public RaidEinstellungen Raid { get; set; }

        /// <summary>Zugriff von anderen Rechnern</summary>
        public HeimnetzEinstellungen Heimnetz { get; set; }

        /// <summary>Abstand der Prüfläufe in Tagen (0 = aus); wirkt nach einem Neustart</summary>
        public double? PruefIntervallTage { get; set; }

        /// <summary>Laufwerksbuchstabe unter Windows, z.B. <c>W:</c>; wirkt nach einem Neustart</summary>
        public string Laufwerk { get; set; }
    }

    /// <summary>
    /// Ein Speicherkonto
    /// </summary>
    public sealed class Konto
    {
        /// <summary>WebDAV-Zugang eines Anbieters (Web.de, GMX, Nextcloud, ...)</summary>
        public const string WebDav = "webdav";

        /// <summary>Lokaler Ordner, z.B. auf einer USB-Platte</summary>
        public const string Ordner = "ordner";

        /// <summary>Eindeutiger Name, unter dem die Blöcke zugeordnet werden; nach dem ersten Schreiben nicht mehr ändern</summary>
        public string Name { get; set; }

        /// <summary><see cref="WebDav"/> oder <see cref="Ordner"/></summary>
        public string Art { get; set; } = WebDav;

        /// <summary>WebDAV-Adresse</summary>
        public string Url { get; set; }

        /// <summary>WebDAV-Anmeldename</summary>
        public string Benutzer { get; set; }

        /// <summary>WebDAV-Passwort, mit dem Hauptschlüssel verschlüsselt (<see cref="EinstellungsSchutz"/>)</summary>
        public string PasswortGeschuetzt { get; set; }

        /// <summary>Nur für Tests: WebDAV ohne HTTPS</summary>
        public bool UnsicheresHttpErlauben { get; set; }

        /// <summary>Ordner bei <see cref="Ordner"/></summary>
        public string Pfad { get; set; }

        /// <summary>Konten, die gemeinsam ausfallen können (gleicher Anbieter), bekommen dieselbe Gruppe</summary>
        public string Ausfallgruppe { get; set; }
    }

    /// <summary>
    /// Name und Redundanz
    /// </summary>
    public sealed class RaidEinstellungen
    {
        /// <summary>Name; bestimmt den Datenordner und damit die Schlüsseldatei, nach dem Anlegen des Schlüssels fest</summary>
        public string Name { get; set; } = "WebRaid";

        /// <inheritdoc cref="RaidKonfiguration.DatenBloecke"/>
        public int DatenBloecke { get; set; } = 2;

        /// <inheritdoc cref="RaidKonfiguration.ParitaetsBloecke"/>
        public int ParitaetsBloecke { get; set; } = 1;

        /// <inheritdoc cref="RaidKonfiguration.AufbewahrungTage"/>
        public double AufbewahrungTage { get; set; } = 7;

        /// <inheritdoc cref="RaidKonfiguration.CacheMB"/>
        public long CacheMB { get; set; } = 1024;
    }

    /// <summary>
    /// Zugriff aus dem Heimnetz
    /// </summary>
    public sealed class HeimnetzEinstellungen
    {
        /// <summary>Andere Rechner dürfen mit Anmeldung zugreifen</summary>
        public bool Erlaubt { get; set; }

        /// <summary>Wer sich anmelden darf</summary>
        public List<WebDavBenutzer> Benutzer { get; set; } = new List<WebDavBenutzer>();
    }

    /// <summary>
    /// Liest und schreibt <see cref="Einstellungen"/> als JSON-Datei
    /// </summary>
    public sealed class EinstellungsSpeicher
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private readonly object sperre = new object();

        /// <summary>Speicher in <paramref name="pfad"/></summary>
        public EinstellungsSpeicher(string pfad)
        {
            Pfad = string.IsNullOrWhiteSpace(pfad) ? throw new ArgumentException("Pfad fehlt", nameof(pfad)) : pfad;
        }

        /// <summary>
        /// Pfad laut Konfiguration (<c>Einstellungen</c>), sonst <c>%LOCALAPPDATA%\WebRaid\einstellungen.json</c> bzw.
        /// <c>~/.local/share/WebRaid/einstellungen.json</c>
        /// </summary>
        public static string StandardPfad(IConfiguration konfiguration)
        {
            var pfad = konfiguration?["Einstellungen"];
            return string.IsNullOrWhiteSpace(pfad)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WebRaid", "einstellungen.json")
                : Environment.ExpandEnvironmentVariables(pfad);
        }

        /// <summary>Die Datei</summary>
        public string Pfad { get; }

        /// <summary>Die gespeicherten Einstellungen, oder leere wenn es die Datei noch nicht gibt</summary>
        public Einstellungen Laden()
        {
            lock (sperre)
            {
                if (!File.Exists(Pfad)) return new Einstellungen();
                return JsonSerializer.Deserialize<Einstellungen>(File.ReadAllText(Pfad), Json) ?? new Einstellungen();
            }
        }

        /// <summary>Speichert so, dass auch bei einem Absturz entweder die alte oder die neue Fassung da ist</summary>
        public void Speichern(Einstellungen einstellungen)
        {
            ArgumentNullException.ThrowIfNull(einstellungen);
            lock (sperre)
            {
                var ordner = Path.GetDirectoryName(Path.GetFullPath(Pfad));
                if (!string.IsNullOrEmpty(ordner)) Directory.CreateDirectory(ordner);
                var neu = Pfad + ".neu";
                File.WriteAllText(neu, JsonSerializer.Serialize(einstellungen, Json));
                File.Move(neu, Pfad, true);
            }
        }

        /// <summary>Lädt, ändert und speichert in einem Schritt</summary>
        public Einstellungen Aendern(Action<Einstellungen> aenderung)
        {
            lock (sperre)
            {
                var e = Laden();
                aenderung(e);
                Speichern(e);
                return e;
            }
        }
    }

    /// <summary>
    /// Verschlüsselt Zugangsdaten in den Einstellungen mit einem aus dem Hauptschlüssel abgeleiteten Schlüssel
    /// (ChaCha20-Poly1305). Ohne Schlüsseldatei bzw. Wiederherstellungscode sind sie also so sicher wie die Daten selbst.
    /// </summary>
    public sealed class EinstellungsSchutz
    {
        private const string Kennung = "v1:";
        private readonly byte[] schluessel;

        /// <summary>Schutz mit dem Hauptschlüssel aus <paramref name="quelle"/></summary>
        public EinstellungsSchutz(ISchluesselQuelle quelle)
        {
            ArgumentNullException.ThrowIfNull(quelle);
            schluessel = HKDF.DeriveKey(HashAlgorithmName.SHA256, quelle.Hauptschluessel.ToArray(), 32, Array.Empty<byte>(),
                Encoding.UTF8.GetBytes("WebRaid/Einstellungen"));
        }

        /// <summary>Verschlüsselt <paramref name="klartext"/>; leer bleibt leer</summary>
        public string Schuetzen(string klartext)
        {
            if (string.IsNullOrEmpty(klartext)) return null;
            var daten = Encoding.UTF8.GetBytes(klartext);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var geheim = new byte[daten.Length];
            var tag = new byte[16];
            using (var aead = new ChaCha20Poly1305(schluessel)) aead.Encrypt(nonce, daten, geheim, tag);
            return Kennung + Convert.ToBase64String(nonce.Concat(geheim).Concat(tag).ToArray());
        }

        /// <summary>Entschlüsselt einen mit <see cref="Schuetzen"/> erzeugten Wert</summary>
        /// <exception cref="CryptographicException">Bei falschem Schlüssel oder verändertem Wert</exception>
        public string Oeffnen(string geschuetzt)
        {
            if (string.IsNullOrEmpty(geschuetzt)) return null;
            if (!geschuetzt.StartsWith(Kennung, StringComparison.Ordinal)) throw new CryptographicException("Unbekanntes Format");
            var alles = Convert.FromBase64String(geschuetzt[Kennung.Length..]);
            if (alles.Length < 28) throw new CryptographicException("Zu kurz");
            var klar = new byte[alles.Length - 28];
            using (var aead = new ChaCha20Poly1305(schluessel))
            {
                aead.Decrypt(alles.AsSpan(0, 12), alles.AsSpan(12, klar.Length), alles.AsSpan(12 + klar.Length), klar);
            }
            return Encoding.UTF8.GetString(klar);
        }
    }
}
