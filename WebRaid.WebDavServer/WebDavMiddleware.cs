using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging;
using WebRaid.VDS;

namespace WebRaid.WebDavServer
{
    /// <summary>
    /// Einstellungen des WebDAV-Zugangs
    /// </summary>
    public sealed class WebDavOptionen
    {
        /// <summary>
        /// Nur Anfragen vom eigenen Rechner annehmen (Standard). Für den Zugriff aus dem Heimnetz, z.B. auf den Pi,
        /// <see langword="false"/> setzen; dann müssen sich andere Rechner mit einem der <see cref="Benutzer"/> anmelden.
        /// </summary>
        public bool NurLokal { get; set; } = true;

        /// <summary>Wer sich aus dem Heimnetz anmelden darf (nur wenn <see cref="NurLokal"/> aus ist)</summary>
        public List<WebDavBenutzer> Benutzer { get; set; } = new List<WebDavBenutzer>();

        /// <summary>
        /// Anmeldung aus dem Heimnetz auch ohne HTTPS annehmen. Das Passwort geht dann lesbar durchs Netz; nur für Tests.
        /// Der Windows-WebDAV-Client schickt es ohnehin nur über HTTPS.
        /// </summary>
        public bool UnsicheresHttpErlauben { get; set; }
    }

    /// <summary>
    /// Ein Zugang für den Zugriff aus dem Heimnetz
    /// </summary>
    public sealed class WebDavBenutzer
    {
        /// <summary>Anmeldename</summary>
        public string Name { get; set; }

        /// <summary>Hash des Passworts, erzeugt mit <see cref="Passwort.Hashen"/> (<c>WebRaid.UI passwort-hash</c>)</summary>
        public string PasswortHash { get; set; }
    }

    /// <summary>
    /// Stellt ein <see cref="RaidDateisystem"/> per WebDAV (RFC 4918, Klasse 1 und 2) bereit, so dass Windows es als
    /// Netzlaufwerk verbinden kann („Netzlaufwerk verbinden“ bzw. <c>net use W: http://localhost:port/</c>).
    /// <para>
    /// Unterstützt: OPTIONS, PROPFIND (Tiefe 0 und 1), GET/HEAD mit Bereichen, PUT, DELETE, MKCOL, MOVE, COPY, PROPPATCH
    /// und LOCK/UNLOCK. Sperren werden nur bestätigt, nicht durchgesetzt (eine Instanz, ein Benutzer); Windows und Office
    /// schreiben ohne erfolgreiche Sperre nicht.
    /// </para>
    /// </summary>
    public sealed class WebDavMiddleware
    {
        private static readonly XNamespace Dav = "DAV:";
        private static readonly FileExtensionContentTypeProvider Typen = new FileExtensionContentTypeProvider();

        private readonly RaidDateisystem fs;
        private readonly WebDavOptionen optionen;
        private readonly ILogger<WebDavMiddleware> logger;
        private readonly ConcurrentDictionary<string, bool> angemeldet = new ConcurrentDictionary<string, bool>();

        /// <summary>
        /// Middleware über <paramref name="fs"/>; als Endpunkt gedacht, ruft also keine weitere Middleware auf
        /// </summary>
        public WebDavMiddleware(RequestDelegate _, RaidDateisystem fs, WebDavOptionen optionen, ILogger<WebDavMiddleware> logger)
        {
            this.fs = fs ?? throw new ArgumentNullException(nameof(fs));
            this.optionen = optionen ?? new WebDavOptionen();
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));

            if (!this.optionen.NurLokal)
            {
                var benutzer = this.optionen.Benutzer ?? new List<WebDavBenutzer>();
                if (benutzer.Count == 0 || benutzer.Any(b => string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.PasswortHash)))
                {
                    throw new InvalidOperationException(
                        "WebDav:NurLokal ist aus, aber unter WebDav:Benutzer fehlt ein Zugang (Name und PasswortHash, siehe 'WebRaid.UI passwort-hash')");
                }
                // Format früh prüfen statt beim ersten Anmeldeversuch
                foreach (var b in benutzer) Passwort.Pruefen("-", b.PasswortHash);
            }
        }

        /// <summary>Bearbeitet eine Anfrage</summary>
        public async Task InvokeAsync(HttpContext context)
        {
            var anfrage = context.Request;
            var antwort = context.Response;
            if (!Zugelassen(context)) return;

            var pfad = Pfad(anfrage.Path);
            var methode = anfrage.Method;
            logger.LogDebug("{Methode} {Pfad}", Bereinigt(methode), Bereinigt(pfad));
            try
            {
                switch (anfrage.Method.ToUpperInvariant())
                {
                    case "OPTIONS": Optionen(antwort); break;
                    case "PROPFIND": await Propfind(context, pfad).ConfigureAwait(false); break;
                    case "GET": await Get(context, pfad, true).ConfigureAwait(false); break;
                    case "HEAD": await Get(context, pfad, false).ConfigureAwait(false); break;
                    case "PUT": await Put(context, pfad).ConfigureAwait(false); break;
                    case "DELETE": await Delete(context, pfad).ConfigureAwait(false); break;
                    case "MKCOL": await Mkcol(context, pfad).ConfigureAwait(false); break;
                    case "MOVE": await MoveOderCopy(context, pfad, true).ConfigureAwait(false); break;
                    case "COPY": await MoveOderCopy(context, pfad, false).ConfigureAwait(false); break;
                    case "PROPPATCH": await Proppatch(context, pfad).ConfigureAwait(false); break;
                    case "LOCK": await Lock(context, pfad).ConfigureAwait(false); break;
                    case "UNLOCK": antwort.StatusCode = StatusCodes.Status204NoContent; break;
                    default: antwort.StatusCode = StatusCodes.Status405MethodNotAllowed; break;
                }
            }
            catch (FileNotFoundException)
            {
                antwort.StatusCode = StatusCodes.Status404NotFound;
            }
            catch (DirectoryNotFoundException)
            {
                antwort.StatusCode = StatusCodes.Status409Conflict;
            }
            catch (ArgumentException e)
            {
                logger.LogInformation(e, "{Methode} {Pfad} abgelehnt", Bereinigt(methode), Bereinigt(pfad));
                antwort.StatusCode = StatusCodes.Status400BadRequest;
            }
            catch (IOException e) when (!antwort.HasStarted)
            {
                logger.LogWarning(e, "{Methode} {Pfad} fehlgeschlagen", Bereinigt(methode), Bereinigt(pfad));
                antwort.StatusCode = StatusCodes.Status409Conflict;
            }
        }

        #region Methoden

        private static void Optionen(HttpResponse antwort)
        {
            antwort.Headers["DAV"] = "1, 2";
            antwort.Headers["MS-Author-Via"] = "DAV";
            antwort.Headers["Allow"] = "OPTIONS, PROPFIND, PROPPATCH, GET, HEAD, PUT, DELETE, MKCOL, MOVE, COPY, LOCK, UNLOCK";
            antwort.StatusCode = StatusCodes.Status200OK;
        }

        private async Task Propfind(HttpContext context, string pfad)
        {
            var tiefe = context.Request.Headers["Depth"].ToString();
            if (tiefe.Equals("infinity", StringComparison.OrdinalIgnoreCase))
            {
                // RFC 4918 9.1: darf abgelehnt werden; Windows fragt ohnehin nur 0 oder 1
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var eintrag = await fs.Info(pfad).ConfigureAwait(false);
            if (eintrag == null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var eintraege = new List<Eintrag> { eintrag };
            if (eintrag.Art == EintragsArt.Ordner && tiefe != "0") eintraege.AddRange(await fs.Auflisten(pfad).ConfigureAwait(false));

            var basis = context.Request.PathBase.Value ?? string.Empty;
            var multistatus = new XElement(Dav + "multistatus", new XAttribute(XNamespace.Xmlns + "D", Dav),
                eintraege.Select(e => new XElement(Dav + "response",
                    new XElement(Dav + "href", Href(basis, e)),
                    new XElement(Dav + "propstat",
                        new XElement(Dav + "prop", Eigenschaften(e)),
                        new XElement(Dav + "status", "HTTP/1.1 200 OK")))));
            await Multistatus(context.Response, multistatus).ConfigureAwait(false);
        }

        private static IEnumerable<XElement> Eigenschaften(Eintrag e)
        {
            yield return new XElement(Dav + "displayname", e.Name);
            yield return new XElement(Dav + "creationdate", e.Erstellt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            yield return new XElement(Dav + "getlastmodified", e.Geaendert.UtcDateTime.ToString("R", CultureInfo.InvariantCulture));
            if (e.Art == EintragsArt.Ordner)
            {
                yield return new XElement(Dav + "resourcetype", new XElement(Dav + "collection"));
                yield break;
            }
            yield return new XElement(Dav + "resourcetype");
            yield return new XElement(Dav + "getcontentlength", e.Laenge.ToString(CultureInfo.InvariantCulture));
            yield return new XElement(Dav + "getcontenttype", Inhaltstyp(e.Name));
            yield return new XElement(Dav + "getetag", Etag(e));
            yield return new XElement(Dav + "supportedlock",
                new XElement(Dav + "lockentry", new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")), new XElement(Dav + "locktype", new XElement(Dav + "write"))));
        }

        private async Task Get(HttpContext context, string pfad, bool mitInhalt)
        {
            var antwort = context.Response;
            var eintrag = await fs.Info(pfad).ConfigureAwait(false);
            if (eintrag == null)
            {
                antwort.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (eintrag.Art == EintragsArt.Ordner)
            {
                await Ordnerseite(context, pfad, mitInhalt).ConfigureAwait(false);
                return;
            }

            antwort.Headers["Accept-Ranges"] = "bytes";
            antwort.Headers["ETag"] = Etag(eintrag);
            antwort.Headers["Last-Modified"] = eintrag.Geaendert.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);
            antwort.ContentType = Inhaltstyp(eintrag.Name);

            var (von, bis) = (0L, eintrag.Laenge - 1);
            var bereich = Bereich(context.Request.Headers["Range"].ToString(), eintrag.Laenge);
            if (bereich == null)
            {
                antwort.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                antwort.Headers["Content-Range"] = $"bytes */{eintrag.Laenge}";
                return;
            }
            if (bereich.Value.Teil)
            {
                (von, bis) = (bereich.Value.Von, bereich.Value.Bis);
                antwort.StatusCode = StatusCodes.Status206PartialContent;
                antwort.Headers["Content-Range"] = $"bytes {von}-{bis}/{eintrag.Laenge}";
            }
            else
            {
                antwort.StatusCode = StatusCodes.Status200OK;
            }
            antwort.ContentLength = Math.Max(0, bis - von + 1);
            if (!mitInhalt || antwort.ContentLength == 0) return;

            await using var stream = await fs.Lesen(pfad).ConfigureAwait(false);
            stream.Position = von;
            var puffer = new byte[81920];
            var rest = bis - von + 1;
            while (rest > 0)
            {
                var n = await stream.ReadAsync(puffer.AsMemory(0, (int)Math.Min(puffer.Length, rest)), context.RequestAborted).ConfigureAwait(false);
                if (n == 0) break;
                await antwort.Body.WriteAsync(puffer.AsMemory(0, n), context.RequestAborted).ConfigureAwait(false);
                rest -= n;
            }
        }

        private async Task Ordnerseite(HttpContext context, string pfad, bool mitInhalt)
        {
            var basis = context.Request.PathBase.Value ?? string.Empty;
            var html = new StringBuilder("<!doctype html><meta charset=\"utf-8\"><title>WebRaid</title><ul>");
            foreach (var e in await fs.Auflisten(pfad).ConfigureAwait(false))
            {
                html.Append($"<li><a href=\"{WebUtility.HtmlEncode(Href(basis, e))}\">{WebUtility.HtmlEncode(e.Name)}{(e.Art == EintragsArt.Ordner ? "/" : "")}</a></li>");
            }
            html.Append("</ul>");
            var daten = Encoding.UTF8.GetBytes(html.ToString());
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength = daten.Length;
            if (mitInhalt) await context.Response.Body.WriteAsync(daten).ConfigureAwait(false);
        }

        private async Task Put(HttpContext context, string pfad)
        {
            var vorher = await fs.Info(pfad).ConfigureAwait(false);
            if (vorher?.Art == EintragsArt.Ordner)
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }
            await fs.Schreiben(pfad, context.Request.Body).ConfigureAwait(false);
            context.Response.StatusCode = vorher == null ? StatusCodes.Status201Created : StatusCodes.Status204NoContent;
        }

        private async Task Delete(HttpContext context, string pfad)
        {
            if (Pfadteile(pfad).Length == 0)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await fs.Loeschen(pfad, rekursiv: true).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }

        private async Task Mkcol(HttpContext context, string pfad)
        {
            if (context.Request.ContentLength > 0)
            {
                context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                return;
            }
            var teile = Pfadteile(pfad);
            if (teile.Length == 0 || await fs.Info(pfad).ConfigureAwait(false) != null)
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }
            var eltern = await fs.Info(Verbinden(teile[..^1])).ConfigureAwait(false);
            if (eltern?.Art != EintragsArt.Ordner)
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                return;
            }
            await fs.OrdnerAnlegen(pfad).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status201Created;
        }

        private async Task MoveOderCopy(HttpContext context, string pfad, bool verschieben)
        {
            var antwort = context.Response;
            var ziel = Ziel(context);
            if (ziel == null || Pfadteile(pfad).Length == 0 || Pfadteile(ziel).Length == 0)
            {
                antwort.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (Pfadteile(pfad).SequenceEqual(Pfadteile(ziel), StringComparer.Ordinal))
            {
                antwort.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var quelle = await fs.Info(pfad).ConfigureAwait(false);
            if (quelle == null)
            {
                antwort.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var ueberschreiben = !context.Request.Headers["Overwrite"].ToString().Equals("F", StringComparison.OrdinalIgnoreCase);
            var vorhanden = await fs.Info(ziel).ConfigureAwait(false);
            var nurSchreibweise = vorhanden != null && string.Equals(vorhanden.Pfad, quelle.Pfad, StringComparison.OrdinalIgnoreCase);
            if (vorhanden != null && !nurSchreibweise)
            {
                if (!ueberschreiben)
                {
                    antwort.StatusCode = StatusCodes.Status412PreconditionFailed;
                    return;
                }
                // RFC 4918 9.9.3: das Ziel wird vorher gelöscht
                await fs.Loeschen(ziel, rekursiv: true).ConfigureAwait(false);
            }

            if (verschieben)
            {
                await fs.Verschieben(pfad, ziel).ConfigureAwait(false);
            }
            else
            {
                await Kopieren(quelle, ziel, context.Request.Headers["Depth"].ToString() != "0").ConfigureAwait(false);
            }
            antwort.StatusCode = vorhanden == null || nurSchreibweise ? StatusCodes.Status201Created : StatusCodes.Status204NoContent;
        }

        private async Task Kopieren(Eintrag quelle, string ziel, bool rekursiv)
        {
            if (quelle.Art == EintragsArt.Datei)
            {
                await using var inhalt = await fs.Lesen(quelle.Pfad).ConfigureAwait(false);
                await fs.Schreiben(ziel, inhalt).ConfigureAwait(false);
                return;
            }
            if (await fs.Info(Verbinden(Pfadteile(ziel)[..^1])).ConfigureAwait(false) == null) throw new DirectoryNotFoundException(ziel);
            await fs.OrdnerAnlegen(ziel).ConfigureAwait(false);
            if (!rekursiv) return;
            foreach (var kind in await fs.Auflisten(quelle.Pfad).ConfigureAwait(false))
            {
                await Kopieren(kind, ziel.TrimEnd('/') + "/" + kind.Name, true).ConfigureAwait(false);
            }
        }

        private async Task Proppatch(HttpContext context, string pfad)
        {
            var eintrag = await fs.Info(pfad).ConfigureAwait(false);
            if (eintrag == null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            // Windows setzt hier Zeitstempel und Attribute; die werden bestätigt, aber nicht gespeichert
            var namen = (await XmlLesen(context.Request).ConfigureAwait(false))?
                .Descendants(Dav + "prop").SelectMany(p => p.Elements()).Select(e => new XElement(e.Name)).ToList()
                ?? new List<XElement>();
            var basis = context.Request.PathBase.Value ?? string.Empty;
            var multistatus = new XElement(Dav + "multistatus", new XAttribute(XNamespace.Xmlns + "D", Dav),
                new XElement(Dav + "response",
                    new XElement(Dav + "href", Href(basis, eintrag)),
                    new XElement(Dav + "propstat",
                        new XElement(Dav + "prop", namen),
                        new XElement(Dav + "status", "HTTP/1.1 200 OK"))));
            await Multistatus(context.Response, multistatus).ConfigureAwait(false);
        }

        private async Task Lock(HttpContext context, string pfad)
        {
            var antwort = context.Response;
            var eintrag = await fs.Info(pfad).ConfigureAwait(false);
            var neu = false;
            if (eintrag == null)
            {
                // RFC 4918 9.10.4: Sperren einer freien Adresse legt eine leere Datei an
                await fs.Schreiben(pfad, Stream.Null).ConfigureAwait(false);
                neu = true;
            }

            var token = context.Request.Headers["If"].ToString() is var wenn && wenn.Contains("opaquelocktoken:")
                ? wenn[wenn.IndexOf("opaquelocktoken:", StringComparison.Ordinal)..].Split('>', ')')[0]
                : "opaquelocktoken:" + Guid.NewGuid();
            var timeout = context.Request.Headers["Timeout"].ToString();
            antwort.Headers["Lock-Token"] = $"<{token}>";
            var prop = new XElement(Dav + "prop", new XAttribute(XNamespace.Xmlns + "D", Dav),
                new XElement(Dav + "lockdiscovery",
                    new XElement(Dav + "activelock",
                        new XElement(Dav + "locktype", new XElement(Dav + "write")),
                        new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")),
                        new XElement(Dav + "depth", "0"),
                        new XElement(Dav + "timeout", string.IsNullOrEmpty(timeout) ? "Second-3600" : timeout.Split(',')[0].Trim()),
                        new XElement(Dav + "locktoken", new XElement(Dav + "href", token)),
                        new XElement(Dav + "lockroot", new XElement(Dav + "href", context.Request.PathBase + context.Request.Path)))));
            await Xml(antwort, prop, neu ? StatusCodes.Status201Created : StatusCodes.Status200OK).ConfigureAwait(false);
        }

        #endregion

        #region Hilfen

        /// <summary>
        /// Lässt Anfragen vom eigenen Rechner immer zu. Andere nur, wenn <see cref="WebDavOptionen.NurLokal"/> aus ist, sie
        /// über HTTPS kommen und sich anmelden. Setzt bei Ablehnung den Status.
        /// </summary>
        private bool Zugelassen(HttpContext context)
        {
            var anfrage = context.Request;
            if (IstLokal(context) && LokalerName(anfrage)) return true;
            if (optionen.NurLokal || !GleicherUrsprung(anfrage))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return false;
            }
            if (!anfrage.IsHttps && !optionen.UnsicheresHttpErlauben)
            {
                logger.LogWarning("Anfrage von {Absender} ohne HTTPS abgewiesen", context.Connection.RemoteIpAddress);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return false;
            }
            if (Angemeldet(anfrage)) return true;

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"WebRaid\", charset=\"UTF-8\"";
            return false;
        }

        private bool Angemeldet(HttpRequest anfrage)
        {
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

            // PBKDF2 ist absichtlich langsam; Windows schickt die Anmeldung mit jeder Anfrage, also Erfolge merken
            var merker = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(name + "\0" + passwort)));
            if (angemeldet.ContainsKey(merker)) return true;

            var benutzer = optionen.Benutzer.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal));
            // Auch für unbekannte Namen rechnen, damit die Antwortzeit nicht verrät, welche Namen es gibt
            var ok = Passwort.Pruefen(passwort, (benutzer ?? optionen.Benutzer[0]).PasswortHash) && benutzer != null;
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
        internal static string Bereinigt(string wert) =>
            wert == null ? null : new string(wert.Select(z => char.IsControl(z) ? '_' : z).ToArray());

        private static string Pfad(PathString pfad) => string.IsNullOrEmpty(pfad.Value) ? "/" : pfad.Value;

        private static string[] Pfadteile(string pfad) => pfad.Split('/', StringSplitOptions.RemoveEmptyEntries);

        private static string Verbinden(IEnumerable<string> teile) => "/" + string.Join("/", teile);

        private static string Href(string basis, Eintrag e)
        {
            var href = basis.TrimEnd('/') + "/" + string.Join("/", Pfadteile(e.Pfad).Select(Uri.EscapeDataString));
            return e.Art == EintragsArt.Ordner && !href.EndsWith('/') ? href + "/" : href;
        }

        private static string Etag(Eintrag e) => $"\"{e.Geaendert.UtcTicks:x}-{e.Laenge:x}\"";

        private static string Inhaltstyp(string name) => Typen.TryGetContentType(name, out var typ) ? typ : "application/octet-stream";

        /// <summary>Ziel aus dem Destination-Kopf, ohne PathBase, oder <see langword="null"/></summary>
        private static string Ziel(HttpContext context)
        {
            var kopf = context.Request.Headers["Destination"].ToString();
            if (string.IsNullOrEmpty(kopf)) return null;
            var pfad = Uri.TryCreate(kopf, UriKind.Absolute, out var uri) ? uri.AbsolutePath : kopf;
            pfad = Uri.UnescapeDataString(pfad);
            var basis = context.Request.PathBase.Value ?? string.Empty;
            if (basis.Length > 0)
            {
                if (!pfad.StartsWith(basis, StringComparison.OrdinalIgnoreCase)) return null;
                pfad = pfad[basis.Length..];
            }
            return string.IsNullOrEmpty(pfad) ? "/" : pfad;
        }

        /// <summary>
        /// Wertet einen einfachen Range-Kopf aus
        /// </summary>
        /// <returns>Den Bereich; Teil = false für alles; <see langword="null"/>, wenn nicht erfüllbar</returns>
        internal static (long Von, long Bis, bool Teil)? Bereich(string kopf, long laenge)
        {
            if (string.IsNullOrWhiteSpace(kopf) || !kopf.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || kopf.Contains(','))
            {
                // Kein oder mehrteiliger Bereich: alles schicken ist erlaubt
                return (0, laenge - 1, false);
            }
            var teile = kopf[6..].Split('-');
            if (teile.Length != 2) return (0, laenge - 1, false);

            long von, bis;
            if (teile[0].Length == 0)
            {
                // Die letzten n Byte
                if (!long.TryParse(teile[1], out var n) || n <= 0) return null;
                von = Math.Max(0, laenge - n);
                bis = laenge - 1;
            }
            else
            {
                if (!long.TryParse(teile[0], out von)) return (0, laenge - 1, false);
                bis = teile[1].Length == 0 || !long.TryParse(teile[1], out var b) ? laenge - 1 : Math.Min(b, laenge - 1);
            }
            if (von >= laenge || von > bis) return null;
            return (von, bis, true);
        }

        private static async Task<XDocument> XmlLesen(HttpRequest anfrage)
        {
            using var leser = new StreamReader(anfrage.Body, Encoding.UTF8);
            var text = await leser.ReadToEndAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return XDocument.Parse(text);
            }
            catch (XmlException)
            {
                return null;
            }
        }

        private static Task Multistatus(HttpResponse antwort, XElement inhalt) => Xml(antwort, inhalt, StatusCodes.Status207MultiStatus);

        private static async Task Xml(HttpResponse antwort, XElement inhalt, int status)
        {
            var daten = Encoding.UTF8.GetBytes(new XDocument(new XDeclaration("1.0", "utf-8", null), inhalt).Declaration + inhalt.ToString(SaveOptions.DisableFormatting));
            antwort.StatusCode = status;
            antwort.ContentType = "application/xml; charset=utf-8";
            antwort.ContentLength = daten.Length;
            await antwort.Body.WriteAsync(daten).ConfigureAwait(false);
        }

        #endregion
    }
}
