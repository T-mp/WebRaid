using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace WebRaid.WebDavServer
{
    /// <summary>
    /// Wer darf zugreifen: der eigene Rechner immer, andere Rechner nur, wenn <see cref="WebDavOptionen.NurLokal"/> aus
    /// ist, über HTTPS und mit Anmeldung. Gilt für das Laufwerk und für die Verwaltungsseiten.
    /// </summary>
    public sealed class Zugangspruefung
    {
        private readonly Func<WebDavOptionen> optionen;
        private readonly ILogger logger;
        private readonly ConcurrentDictionary<string, bool> angemeldet = new ConcurrentDictionary<string, bool>();

        /// <summary>Prüft gegen die jeweils aktuellen <paramref name="optionen"/></summary>
        public Zugangspruefung(Func<WebDavOptionen> optionen, ILogger logger)
        {
            this.optionen = optionen ?? throw new ArgumentNullException(nameof(optionen));
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>
        /// Prüft die Einstellungen: ohne <see cref="WebDavOptionen.NurLokal"/> muss es mindestens einen vollständigen Zugang geben
        /// </summary>
        /// <exception cref="InvalidOperationException">Wenn ein Zugang fehlt</exception>
        /// <exception cref="FormatException">Wenn ein Passwort-Hash kaputt ist</exception>
        public static void Pruefen(WebDavOptionen optionen)
        {
            if (optionen == null || optionen.NurLokal) return;
            var benutzer = optionen.Benutzer ?? new List<WebDavBenutzer>();
            if (benutzer.Count == 0 || benutzer.Any(b => string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.PasswortHash)))
            {
                throw new InvalidOperationException(
                    "WebDav:NurLokal ist aus, aber unter WebDav:Benutzer fehlt ein Zugang (Name und PasswortHash, siehe 'WebRaid.UI passwort-hash')");
            }
            // Format früh prüfen statt beim ersten Anmeldeversuch
            foreach (var b in benutzer) Passwort.Pruefen("-", b.PasswortHash);
        }

        /// <summary>Lässt die Anfrage zu oder setzt den Status der Ablehnung (403 bzw. 401 mit Anmeldeaufforderung)</summary>
        public bool Zugelassen(HttpContext context)
        {
            var anfrage = context.Request;
            if (IstLokal(context) && LokalerName(anfrage)) return true;

            var aktuell = optionen() ?? new WebDavOptionen();
            if (aktuell.NurLokal || !GleicherUrsprung(anfrage))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return false;
            }
            if (!anfrage.IsHttps && !aktuell.UnsicheresHttpErlauben)
            {
                logger.LogWarning("Anfrage von {Absender} ohne HTTPS abgewiesen", context.Connection.RemoteIpAddress);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return false;
            }
            if (Angemeldet(anfrage, aktuell)) return true;

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"WebRaid\", charset=\"UTF-8\"";
            return false;
        }

        /// <summary>
        /// Für Änderungen über Formulare (Schutz gegen fremde Webseiten, CSRF): die Anfrage muss einen <c>Origin</c>
        /// oder <c>Referer</c> vom selben Host tragen. Browser schicken bei Formularen mindestens einen davon.
        /// </summary>
        public static bool AusEigenerSeite(HttpRequest anfrage)
        {
            var herkunft = anfrage.Headers.Origin.ToString();
            if (string.IsNullOrEmpty(herkunft)) herkunft = anfrage.Headers.Referer.ToString();
            return !string.IsNullOrEmpty(herkunft) && Uri.TryCreate(herkunft, UriKind.Absolute, out var uri) &&
                   string.Equals(uri.Authority, anfrage.Host.Value, StringComparison.OrdinalIgnoreCase);
        }

        private bool Angemeldet(HttpRequest anfrage, WebDavOptionen aktuell)
        {
            var benutzerListe = aktuell.Benutzer ?? new List<WebDavBenutzer>();
            if (benutzerListe.Count == 0) return false;
            if (!AuthenticationHeaderValue.TryParse(anfrage.Headers.Authorization.ToString(), out var kopf) ||
                !string.Equals(kopf.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(kopf.Parameter))
            {
                return false;
            }

            string name, passwort;
            try
            {
                var text = Encoding.UTF8.GetString(Convert.FromBase64String(kopf.Parameter));
                var trenner = text.IndexOf(':');
                if (trenner <= 0) return false;
                name = text[..trenner];
                passwort = text[(trenner + 1)..];
            }
            catch (FormatException)
            {
                return false;
            }

            var benutzer = benutzerListe.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal));
            // PBKDF2 ist absichtlich langsam; Windows schickt die Anmeldung mit jeder Anfrage, also Erfolge merken.
            // Der gespeicherte Hash gehört zum Merker, damit ein geändertes Passwort sofort gilt.
            var merker = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(name + "\0" + passwort + "\0" + benutzer?.PasswortHash)));
            if (benutzer != null && angemeldet.ContainsKey(merker)) return true;

            // Auch für unbekannte Namen rechnen, damit die Antwortzeit nicht verrät, welche Namen es gibt
            var ok = Passwort.Pruefen(passwort, (benutzer ?? benutzerListe[0]).PasswortHash) && benutzer != null;
            if (!ok)
            {
                logger.LogWarning("Anmeldung als {Name} fehlgeschlagen", Bereinigt(name));
                return false;
            }
            angemeldet[merker] = true;
            return true;
        }

        /// <summary>Ein mitgeschickter <c>Origin</c> muss zum angefragten Host passen (Schutz gegen fremde Webseiten)</summary>
        internal static bool GleicherUrsprung(HttpRequest anfrage)
        {
            var herkunft = anfrage.Headers.Origin.ToString();
            if (string.IsNullOrEmpty(herkunft)) return true;
            return Uri.TryCreate(herkunft, UriKind.Absolute, out var uri) &&
                   string.Equals(uri.Authority, anfrage.Host.Value, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IstLokal(HttpContext context)
        {
            var ip = context.Connection.RemoteIpAddress;
            return ip == null || IPAddress.IsLoopback(ip);
        }

        /// <summary>
        /// Schutz gegen DNS-Rebinding: eine fremde Webseite kann ihren Namen auf 127.0.0.1 zeigen lassen und wäre dann
        /// für den Browser „gleicher Ursprung“. Die Anfrage kommt zwar vom eigenen Rechner, trägt aber ihren Namen im
        /// <c>Host</c>-Kopf. Angenommen werden daher nur Anfragen an localhost/127.x/[::1] und, falls der Browser einen
        /// <c>Origin</c>-Kopf mitschickt, nur von solchen Seiten.
        /// </summary>
        internal static bool LokalerName(HttpRequest anfrage)
        {
            if (!anfrage.Host.HasValue || !IstLoopbackName(anfrage.Host.Host)) return false;
            var herkunft = anfrage.Headers.Origin.ToString();
            if (string.IsNullOrEmpty(herkunft)) return true;
            return Uri.TryCreate(herkunft, UriKind.Absolute, out var uri) && IstLoopbackName(uri.Host);
        }

        private static bool IstLoopbackName(string name)
        {
            if (string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            return IPAddress.TryParse(name.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);
        }

        /// <summary>Für das Protokoll: Steuerzeichen (z.B. Zeilenumbrüche) aus Werten des Absenders entfernen</summary>
        public static string Bereinigt(string wert) =>
            wert == null ? null : new string(wert.Select(z => char.IsControl(z) ? '_' : z).ToArray());
    }
}
