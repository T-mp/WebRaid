using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using tmp.dotnet.Logging.Extensions.Interpolation;
using WebRaid.WebDavServer;

namespace WebRaid.Verwaltung
{
    /// <summary>
    /// Die Verwaltungsoberfläche unter <c>/_verwaltung/</c>: Schlüssel, Konten, Redundanz, Heimnetz-Zugang, Prüflauf.
    /// Zugriff wie beim Laufwerk (eigener Rechner frei, Heimnetz nur mit Anmeldung über HTTPS); Änderungen nur aus der
    /// eigenen Seite heraus (Schutz gegen fremde Webseiten).
    /// </summary>
    public sealed class VerwaltungsMiddleware
    {
        /// <summary>Wo die Oberfläche liegt</summary>
        public const string Basis = "/_verwaltung";

        private static readonly Regex NamensMuster = new Regex("^[A-Za-z0-9][A-Za-z0-9_-]{0,39}$", RegexOptions.CultureInvariant);
        private static readonly Regex LaufwerksMuster = new Regex("^[A-Za-z]:?$", RegexOptions.CultureInvariant);

        private static readonly Dictionary<string, string> Erfolge = new Dictionary<string, string>
        {
            ["schluessel"] = "Schlüssel wiederhergestellt.",
            ["konto"] = "Konto gespeichert.",
            ["entfernt"] = "Konto entfernt. Was darauf lag, legt der nächste Prüflauf auf den übrigen Konten neu ab.",
            ["getestet"] = "Verbindungstest ausgeführt.",
            ["uebernommen"] = "Einstellungen aus der appsettings.json übernommen; Passwörter sind jetzt verschlüsselt gespeichert.",
            ["raid"] = "RAID-Einstellungen gespeichert. Sie gelten für neu geschriebene Dateien.",
            ["heimnetz"] = "Heimnetz-Zugang gespeichert.",
            ["pruefung"] = "Gespeichert; wirkt nach einem Neustart des Dienstes.",
            ["pruefen"] = "Prüflauf gestartet."
        };

        private readonly RaidHalter halter;
        private readonly IConfiguration konfiguration;
        private readonly Pruefdienst pruefdienst;
        private readonly Zugangspruefung zugang;
        private readonly ILogger<VerwaltungsMiddleware> logger;

        /// <summary>Oberfläche über <paramref name="halter"/>; <paramref name="pruefdienst"/> ist optional</summary>
        public VerwaltungsMiddleware(RequestDelegate _, RaidHalter halter, IConfiguration konfiguration, ILogger<VerwaltungsMiddleware> logger,
            Pruefdienst pruefdienst = null)
        {
            this.halter = halter ?? throw new ArgumentNullException(nameof(halter));
            this.konfiguration = konfiguration ?? throw new ArgumentNullException(nameof(konfiguration));
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
            this.pruefdienst = pruefdienst;
            zugang = new Zugangspruefung(() => halter.Optionen, logger);
        }

        /// <summary>Bearbeitet eine Anfrage unterhalb von <see cref="Basis"/></summary>
        public async Task InvokeAsync(HttpContext context)
        {
            var anfrage = context.Request;
            var antwort = context.Response;
            if (!zugang.Zugelassen(context)) return;

            antwort.Headers.CacheControl = "no-store";
            antwort.Headers.XFrameOptions = "DENY";
            antwort.Headers.XContentTypeOptions = "nosniff";
            antwort.Headers["Referrer-Policy"] = "same-origin";
            antwort.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'";

            var pfad = (anfrage.Path.Value ?? "/").TrimEnd('/');
            if (HttpMethods.IsGet(anfrage.Method) || HttpMethods.IsHead(anfrage.Method))
            {
                if (pfad.Length > 0)
                {
                    antwort.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                var ok = anfrage.Query["ok"].ToString();
                await Seite(context, Erfolge.GetValueOrDefault(ok), null).ConfigureAwait(false);
                return;
            }
            if (!HttpMethods.IsPost(anfrage.Method))
            {
                antwort.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }
            if (!Zugangspruefung.AusEigenerSeite(anfrage) || !anfrage.HasFormContentType)
            {
                antwort.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var form = await anfrage.ReadFormAsync().ConfigureAwait(false);
            try
            {
                switch (pfad)
                {
                    case "/schluessel/anlegen":
                        await SchluesselAnlegen(context).ConfigureAwait(false);
                        return;
                    case "/schluessel/wiederherstellen":
                        halter.SchluesselWiederherstellen(Wert(form, "code") ?? throw new ArgumentException("Bitte den Wiederherstellungscode eingeben"));
                        await halter.Neuaufbauen().ConfigureAwait(false);
                        Weiter(context, "schluessel");
                        return;
                    case "/konten/hinzufuegen":
                        await KontoHinzufuegen(form).ConfigureAwait(false);
                        Weiter(context, "konto");
                        return;
                    case "/konten/entfernen":
                        await KontoEntfernen(Wert(form, "name")).ConfigureAwait(false);
                        Weiter(context, "entfernt");
                        return;
                    case "/konten/testen":
                        await halter.KontoTesten(Wert(form, "name") ?? "").ConfigureAwait(false);
                        Weiter(context, "getestet");
                        return;
                    case "/konten/uebernehmen":
                        await Uebernehmen().ConfigureAwait(false);
                        Weiter(context, "uebernommen");
                        return;
                    case "/raid":
                        await RaidSpeichern(form).ConfigureAwait(false);
                        Weiter(context, "raid");
                        return;
                    case "/heimnetz":
                        HeimnetzSpeichern(form);
                        Weiter(context, "heimnetz");
                        return;
                    case "/heimnetz/benutzer":
                        BenutzerHinzufuegen(form);
                        Weiter(context, "heimnetz");
                        return;
                    case "/heimnetz/entfernen":
                        BenutzerEntfernen(Wert(form, "name"));
                        Weiter(context, "heimnetz");
                        return;
                    case "/pruefung":
                        PruefungSpeichern(form);
                        Weiter(context, "pruefung");
                        return;
                    case "/pruefen":
                        if (pruefdienst == null) throw new InvalidOperationException("Kein Prüfdienst");
                        _ = Task.Run(pruefdienst.EinmalPruefen);
                        Weiter(context, "pruefen");
                        return;
                    default:
                        antwort.StatusCode = StatusCodes.Status404NotFound;
                        return;
                }
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is IOException ||
                                      e is FormatException || e is CryptographicException || e is PlatformNotSupportedException)
            {
                logger.Information(e, $"Verwaltung: {pfad:=Pfad} abgelehnt");
                antwort.StatusCode = StatusCodes.Status400BadRequest;
                await Seite(context, null, e.Message).ConfigureAwait(false);
            }
        }

        private static void Weiter(HttpContext context, string ok)
        {
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
            context.Response.Headers.Location = context.Request.PathBase + "/?ok=" + ok;
        }

        private static string Wert(IFormCollection form, string name)
        {
            var wert = form[name].ToString().Trim();
            return wert.Length == 0 ? null : wert;
        }

        #region Aktionen

        private async Task SchluesselAnlegen(HttpContext context)
        {
            var code = halter.SchluesselAnlegen();
            await halter.Neuaufbauen().ConfigureAwait(false);

            var inhalt = new StringBuilder();
            inhalt.Append("<section><h2>Wiederherstellungscode</h2>")
                .Append("<p>Der Schlüssel ist angelegt. <strong>Diesen Code jetzt ausdrucken oder abschreiben und sicher aufbewahren.</strong> ")
                .Append("Er wird nirgends gespeichert und nur dieses eine Mal angezeigt. Ohne Schlüsseldatei und ohne Code sind die Daten verloren.</p>")
                .Append("<p class=\"code\">").Append(H(code)).Append("</p>")
                .Append("<p><a href=\"").Append(H(context.Request.PathBase)).Append("/\">Weiter zur Verwaltung</a></p></section>");
            await Schreiben(context, "Wiederherstellungscode", inhalt.ToString()).ConfigureAwait(false);
        }

        private async Task KontoHinzufuegen(IFormCollection form)
        {
            var name = Wert(form, "name") ?? throw new ArgumentException("Bitte einen Namen angeben");
            if (!NamensMuster.IsMatch(name)) throw new ArgumentException("Name: nur Buchstaben, Ziffern, '-' und '_' (höchstens 40 Zeichen)");
            if (halter.Konten.Any(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"Es gibt schon ein Konto '{name}'");
            }
            KontenAusVerwaltung();

            var art = Wert(form, "art") == Konto.Ordner ? Konto.Ordner : Konto.WebDav;
            var konto = new Konto { Name = name, Art = art, Ausfallgruppe = Wert(form, "gruppe") };
            if (art == Konto.Ordner)
            {
                konto.Pfad = Wert(form, "pfad") ?? throw new ArgumentException("Bitte den Ordner angeben");
            }
            else
            {
                konto.Url = Wert(form, "url") ?? throw new ArgumentException("Bitte die WebDAV-Adresse angeben");
                if (!Uri.TryCreate(konto.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback))
                {
                    throw new ArgumentException("Die Adresse muss mit https:// beginnen");
                }
                konto.Benutzer = Wert(form, "benutzer");
                var passwort = form["passwort"].ToString();
                konto.PasswortGeschuetzt = string.IsNullOrEmpty(passwort) ? null : halter.Schutz().Schuetzen(passwort);
            }
            // Probebau, damit offensichtliche Fehler gleich auffallen
            halter.KontoErstellen(konto, konto.Art == Konto.WebDav ? halter.Schutz() : null);

            halter.Speicher.Aendern(e => (e.Konten ??= new List<Konto>()).Add(konto));
            await halter.Neuaufbauen().ConfigureAwait(false);
        }

        private async Task KontoEntfernen(string name)
        {
            KontenAusVerwaltung();
            var entfernt = false;
            halter.Speicher.Aendern(e => entfernt = e.Konten.RemoveAll(k => k.Name == name) > 0);
            if (!entfernt) throw new ArgumentException($"Kein Konto '{name}'");
            await halter.Neuaufbauen().ConfigureAwait(false);
        }

        /// <summary>Konten aus der appsettings.json lassen sich hier nicht ändern; erst übernehmen</summary>
        private void KontenAusVerwaltung()
        {
            if (halter.Einstellungen.Konten == null && halter.Konten.Count > 0)
            {
                throw new InvalidOperationException("Die Konten stehen noch in der appsettings.json. Bitte erst „In die Verwaltung übernehmen“.");
            }
        }

        private async Task Uebernehmen()
        {
            var schutz = halter.Schutz();
            var raid = halter.RaidKonfiguration;
            var optionen = halter.Optionen;
            var konten = konfiguration.GetSection("WebDavNode:Knoten").GetChildren().Select(s => new Konto
                {
                    Name = s["Name"],
                    Art = Konto.WebDav,
                    Url = s["Url"],
                    Benutzer = s["Benutzer"],
                    PasswortGeschuetzt = schutz.Schuetzen(s["Passwort"]),
                    UnsicheresHttpErlauben = string.Equals(s["UnsicheresHttpErlauben"], "true", StringComparison.OrdinalIgnoreCase),
                    Ausfallgruppe = raid.Ausfallgruppen.GetValueOrDefault(s["Name"] ?? "")
                })
                .Concat(konfiguration.GetSection("LokalNode:Pfade").GetChildren().Select(s => new Konto
                {
                    Name = s["Name"],
                    Art = Konto.Ordner,
                    Pfad = s["Pfad"],
                    Ausfallgruppe = raid.Ausfallgruppen.GetValueOrDefault(s["Name"] ?? "")
                }))
                .Where(k => raid.Knoten.Count == 0 || raid.Knoten.Contains(k.Name))
                .ToList();

            halter.Speicher.Aendern(e =>
            {
                e.Konten = konten;
                e.Raid ??= new RaidEinstellungen
                {
                    Name = raid.Name,
                    DatenBloecke = raid.DatenBloecke,
                    ParitaetsBloecke = raid.ParitaetsBloecke,
                    AufbewahrungTage = raid.AufbewahrungTage,
                    CacheMB = raid.CacheMB
                };
                e.Heimnetz ??= new HeimnetzEinstellungen { Erlaubt = !optionen.NurLokal, Benutzer = optionen.Benutzer ?? new List<WebDavBenutzer>() };
            });
            await halter.Neuaufbauen().ConfigureAwait(false);
        }

        private async Task RaidSpeichern(IFormCollection form)
        {
            var bisher = halter.RaidKonfiguration;
            var name = Wert(form, "name") ?? bisher.Name;
            if (halter.SchluesselVorhanden && name != bisher.Name)
            {
                throw new InvalidOperationException("Der Name lässt sich nach dem Anlegen des Schlüssels nicht mehr ändern");
            }
            if (!NamensMuster.IsMatch(name)) throw new ArgumentException("Name: nur Buchstaben, Ziffern, '-' und '_'");

            var k = Zahl(form, "k", 1, 16, "Datenblöcke");
            var m = Zahl(form, "m", 0, 16, "Paritätsblöcke");
            var aufbewahrung = Zahl(form, "aufbewahrung", 0, 3650, "Aufbewahrung");
            var cache = Zahl(form, "cache", 0, 1_000_000, "Zwischenspeicher");
            var gruppen = Ausfallgruppen();
            if (gruppen > 0 && k + m > gruppen)
            {
                throw new ArgumentException($"{k} + {m} Blöcke brauchen {k + m} unabhängige Konten, es gibt aber nur {gruppen} (Ausfallgruppen zählen als eins)");
            }

            halter.Speicher.Aendern(e => e.Raid = new RaidEinstellungen
            {
                Name = name, DatenBloecke = k, ParitaetsBloecke = m, AufbewahrungTage = aufbewahrung, CacheMB = cache
            });
            await halter.Neuaufbauen().ConfigureAwait(false);
        }

        private int Ausfallgruppen() =>
            halter.Konten.Select(k => string.IsNullOrWhiteSpace(k.Ausfallgruppe) ? "konto:" + k.Name : "gruppe:" + k.Ausfallgruppe.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();

        private static int Zahl(IFormCollection form, string feld, int min, int max, string bezeichnung)
        {
            if (!int.TryParse(Wert(form, feld), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wert) || wert < min || wert > max)
            {
                throw new ArgumentException($"{bezeichnung}: bitte eine Zahl von {min} bis {max}");
            }
            return wert;
        }

        private void HeimnetzSpeichern(IFormCollection form)
        {
            var erlaubt = form["erlaubt"].ToString() == "ja";
            halter.Speicher.Aendern(e =>
            {
                e.Heimnetz ??= HeimnetzAusKonfiguration();
                if (erlaubt && e.Heimnetz.Benutzer.Count == 0) throw new InvalidOperationException("Bitte erst einen Benutzer anlegen");
                e.Heimnetz.Erlaubt = erlaubt;
            });
            halter.EinstellungenNeuLaden();
        }

        private void BenutzerHinzufuegen(IFormCollection form)
        {
            var name = Wert(form, "name") ?? throw new ArgumentException("Bitte einen Namen angeben");
            if (!NamensMuster.IsMatch(name)) throw new ArgumentException("Name: nur Buchstaben, Ziffern, '-' und '_'");
            var passwort = form["passwort"].ToString();
            if (passwort.Length < 10) throw new ArgumentException("Das Passwort muss mindestens 10 Zeichen haben");
            if (passwort != form["wiederholen"].ToString()) throw new ArgumentException("Die Passwörter sind nicht gleich");

            var hash = Passwort.Hashen(passwort);
            halter.Speicher.Aendern(e =>
            {
                e.Heimnetz ??= HeimnetzAusKonfiguration();
                e.Heimnetz.Benutzer.RemoveAll(b => b.Name == name);
                e.Heimnetz.Benutzer.Add(new WebDavBenutzer { Name = name, PasswortHash = hash });
            });
            halter.EinstellungenNeuLaden();
        }

        private void BenutzerEntfernen(string name)
        {
            halter.Speicher.Aendern(e =>
            {
                e.Heimnetz ??= HeimnetzAusKonfiguration();
                if (e.Heimnetz.Benutzer.RemoveAll(b => b.Name == name) == 0) throw new ArgumentException($"Kein Benutzer '{name}'");
                if (e.Heimnetz.Benutzer.Count == 0) e.Heimnetz.Erlaubt = false;
            });
            halter.EinstellungenNeuLaden();
        }

        private HeimnetzEinstellungen HeimnetzAusKonfiguration()
        {
            var optionen = konfiguration.GetSection("WebDav").Get<WebDavOptionen>() ?? new WebDavOptionen();
            return new HeimnetzEinstellungen { Erlaubt = !optionen.NurLokal, Benutzer = optionen.Benutzer ?? new List<WebDavBenutzer>() };
        }

        private void PruefungSpeichern(IFormCollection form)
        {
            var intervall = Zahl(form, "intervall", 0, 365, "Abstand");
            var laufwerk = Wert(form, "laufwerk");
            if (laufwerk != null && !LaufwerksMuster.IsMatch(laufwerk)) throw new ArgumentException("Laufwerk: ein Buchstabe, z.B. W:");
            halter.Speicher.Aendern(e =>
            {
                e.PruefIntervallTage = intervall;
                e.Laufwerk = laufwerk == null ? "" : char.ToUpperInvariant(laufwerk[0]) + ":";
            });
            halter.EinstellungenNeuLaden();
        }

        #endregion

        #region Seite

        private async Task Seite(HttpContext context, string erfolg, string fehler)
        {
            var b = H(context.Request.PathBase);
            var s = new StringBuilder();
            if (erfolg != null) s.Append("<p class=\"ok\">").Append(H(erfolg)).Append("</p>");
            if (fehler != null) s.Append("<p class=\"fehler\">").Append(H(fehler)).Append("</p>");

            // Status
            s.Append("<section><h2>Status</h2>");
            if (halter.Dateisystem != null)
            {
                s.Append("<p class=\"ok\">Bereit. Laufwerk verbinden: <code>net use W: ").Append(H(Adresse(context))).Append("</code></p>");
            }
            else
            {
                s.Append("<p class=\"fehler\">Nicht bereit: ").Append(H(halter.Fehler)).Append("</p>");
            }
            s.Append("</section>");

            Schluesselteil(s, b);
            Kontenteil(s, b);
            Raidteil(s, b);
            Heimnetzteil(s, b);
            Pruefungsteil(s, b);

            await Schreiben(context, "WebRaid – Verwaltung", s.ToString()).ConfigureAwait(false);
        }

        private static string Adresse(HttpContext context) => $"{context.Request.Scheme}://{context.Request.Host}/";

        private void Schluesselteil(StringBuilder s, string b)
        {
            var k = halter.RaidKonfiguration;
            s.Append("<section><h2>1. Schlüssel</h2>");
            if (halter.SchluesselVorhanden)
            {
                s.Append("<p>Vorhanden (<code>").Append(H(k.SchluesselPfad)).Append("</code>). Den Wiederherstellungscode gut aufbewahren.</p>");
            }
            else
            {
                s.Append("<p>Alles wird mit einem Hauptschlüssel verschlüsselt. Beim Anlegen entsteht ein Wiederherstellungscode, der einzige Weg zurück, wenn dieser Rechner verloren geht.</p>")
                    .Append(Formular(b, "/schluessel/anlegen", "", "Neuen Schlüssel anlegen"))
                    .Append("<p>Oder auf einem neuen Rechner den vorhandenen Code eingeben:</p>")
                    .Append(Formular(b, "/schluessel/wiederherstellen",
                        Feld("Wiederherstellungscode", "<input name=\"code\" size=\"70\" autocomplete=\"off\" required>"), "Wiederherstellen"));
            }
            s.Append("</section>");
        }

        private void Kontenteil(StringBuilder s, string b)
        {
            var konten = halter.Konten;
            var ausAppsettings = halter.Einstellungen.Konten == null && konten.Count > 0;
            s.Append("<section><h2>2. Konten</h2>");
            if (konten.Count == 0)
            {
                s.Append("<p>Noch keine Konten. Mindestens so viele wie Daten- plus Paritätsblöcke, aus unabhängigen Anbietern.</p>");
            }
            else
            {
                s.Append("<table><tr><th>Name</th><th>Art</th><th>Ort</th><th>Ausfallgruppe</th><th>Test</th><th></th></tr>");
                foreach (var k in konten)
                {
                    halter.Testergebnisse.TryGetValue(k.Name ?? "", out var test);
                    s.Append("<tr><td>").Append(H(k.Name)).Append("</td><td>").Append(k.Art == Konto.Ordner ? "Ordner" : "WebDAV")
                        .Append("</td><td><code>").Append(H(k.Ort)).Append("</code></td><td>").Append(H(k.Ausfallgruppe))
                        .Append("</td><td>").Append(H(test)).Append("</td><td class=\"knoepfe\">")
                        .Append(Formular(b, "/konten/testen", Versteckt("name", k.Name), "Testen"));
                    if (!ausAppsettings)
                    {
                        s.Append(Formular(b, "/konten/entfernen", Versteckt("name", k.Name), "Entfernen"));
                    }
                    s.Append("</td></tr>");
                }
                s.Append("</table>");
            }

            if (ausAppsettings)
            {
                s.Append("<p>Diese Konten stehen in der <code>appsettings.json</code>. Zum Ändern hier übernehmen (Passwörter werden dabei verschlüsselt; danach können sie aus der appsettings.json raus):</p>")
                    .Append(Formular(b, "/konten/uebernehmen", "", "In die Verwaltung übernehmen"));
            }
            else if (!halter.SchluesselVorhanden)
            {
                s.Append("<p>Konten lassen sich anlegen, sobald es einen Schlüssel gibt (Passwörter werden damit verschlüsselt).</p>");
            }
            else
            {
                s.Append("<h3>Konto hinzufügen</h3>").Append(Formular(b, "/konten/hinzufuegen",
                    Feld("Art", "<select name=\"art\"><option value=\"webdav\">WebDAV (Web.de, GMX, Nextcloud, …)</option><option value=\"ordner\">Ordner (z.B. USB-Platte)</option></select>") +
                    Feld("Name", "<input name=\"name\" required placeholder=\"WebDe1\">") +
                    Feld("WebDAV-Adresse", "<input name=\"url\" size=\"50\" placeholder=\"https://webdav.smartdrive.web.de/webraid\">") +
                    Feld("Benutzer", "<input name=\"benutzer\" autocomplete=\"off\">") +
                    Feld("Passwort", "<input name=\"passwort\" type=\"password\" autocomplete=\"new-password\">") +
                    Feld("Ordner", "<input name=\"pfad\" size=\"50\" placeholder=\"D:\\WebRaid\">") +
                    Feld("Ausfallgruppe", "<input name=\"gruppe\" placeholder=\"z.B. UnitedInternet für Web.de und GMX\">"),
                    "Hinzufügen"));
            }
            s.Append("</section>");
        }

        private void Raidteil(StringBuilder s, string b)
        {
            var k = halter.RaidKonfiguration;
            var nutzbar = (double)k.DatenBloecke / (k.DatenBloecke + k.ParitaetsBloecke);
            s.Append("<section><h2>3. Redundanz</h2><p>Jede Datei wird in ").Append(k.DatenBloecke).Append(" Daten- und ")
                .Append(k.ParitaetsBloecke).Append(" Paritätsblöcke zerlegt: nutzbar sind ").Append(nutzbar.ToString("P0", CultureInfo.GetCultureInfo("de-DE")))
                .Append(" des belegten Platzes, und ").Append(k.ParitaetsBloecke).Append(k.ParitaetsBloecke == 1 ? " Konto darf" : " Konten dürfen")
                .Append(" gleichzeitig ausfallen. Änderungen gelten für neu geschriebene Dateien.</p>");
            var name = halter.SchluesselVorhanden
                ? $"<input name=\"name\" value=\"{H(k.Name)}\" readonly>"
                : $"<input name=\"name\" value=\"{H(k.Name)}\" required>";
            s.Append(Formular(b, "/raid",
                Feld("Name", name) +
                Feld("Datenblöcke", $"<input name=\"k\" type=\"number\" min=\"1\" max=\"16\" value=\"{k.DatenBloecke}\">") +
                Feld("Paritätsblöcke", $"<input name=\"m\" type=\"number\" min=\"0\" max=\"16\" value=\"{k.ParitaetsBloecke}\">") +
                Feld("Alte Versionen aufbewahren (Tage)", $"<input name=\"aufbewahrung\" type=\"number\" min=\"0\" value=\"{k.AufbewahrungTage.ToString(CultureInfo.InvariantCulture)}\">") +
                Feld("Zwischenspeicher (MB)", $"<input name=\"cache\" type=\"number\" min=\"0\" value=\"{k.CacheMB}\">"),
                "Speichern"));
            s.Append("</section>");
        }

        private void Heimnetzteil(StringBuilder s, string b)
        {
            var optionen = halter.Optionen;
            s.Append("<section><h2>4. Zugriff aus dem Heimnetz</h2><p>Für den Betrieb z.B. auf einem Raspberry Pi: andere Rechner verbinden das Laufwerk mit Anmeldung. ")
                .Append("Das geht nur über HTTPS; Adresse und Zertifikat stehen unter <code>Kestrel</code> in der appsettings.json (siehe README).</p>")
                .Append("<p>Zurzeit: <strong>").Append(optionen.NurLokal ? "nur dieser Rechner" : "auch aus dem Heimnetz").Append("</strong></p>");
            var benutzer = halter.Einstellungen.Heimnetz?.Benutzer ?? optionen.Benutzer ?? new List<WebDavBenutzer>();
            if (benutzer.Count > 0)
            {
                s.Append("<table><tr><th>Benutzer</th><th></th></tr>");
                foreach (var u in benutzer)
                {
                    s.Append("<tr><td>").Append(H(u.Name)).Append("</td><td>")
                        .Append(Formular(b, "/heimnetz/entfernen", Versteckt("name", u.Name), "Entfernen")).Append("</td></tr>");
                }
                s.Append("</table>");
            }
            s.Append(Formular(b, "/heimnetz/benutzer",
                    Feld("Benutzer", "<input name=\"name\" required autocomplete=\"off\">") +
                    Feld("Passwort (mind. 10 Zeichen)", "<input name=\"passwort\" type=\"password\" required autocomplete=\"new-password\">") +
                    Feld("Wiederholen", "<input name=\"wiederholen\" type=\"password\" required autocomplete=\"new-password\">"),
                    "Benutzer anlegen"))
                .Append(Formular(b, "/heimnetz",
                    Feld("Zugriff aus dem Heimnetz",
                        $"<select name=\"erlaubt\"><option value=\"nein\"{(optionen.NurLokal ? " selected" : "")}>aus</option><option value=\"ja\"{(optionen.NurLokal ? "" : " selected")}>an</option></select>"),
                    "Speichern"));
            s.Append("</section>");
        }

        private void Pruefungsteil(StringBuilder s, string b)
        {
            var intervall = halter.Einstellungen.PruefIntervallTage ??
                            (konfiguration.GetSection("Pruefung").Get<PruefOptionen>() ?? new PruefOptionen()).IntervallTage;
            var laufwerk = halter.Einstellungen.Laufwerk ?? konfiguration["Laufwerk:Buchstabe"];
            s.Append("<section><h2>5. Prüflauf und Laufwerk</h2>");
            if (pruefdienst != null)
            {
                s.Append("<p>Letzter Prüflauf: ").Append(pruefdienst.LetzterLauf?.ToLocalTime().ToString("g", CultureInfo.GetCultureInfo("de-DE")) ?? "noch keiner");
                var e = pruefdienst.LetztesErgebnis;
                if (e != null)
                {
                    s.Append(e.Fehlerfrei ? " – alles in Ordnung" : $" – {e.FehlendeBloecke} Blöcke fehlten, {e.ReparierteBloecke} repariert")
                        .Append($" ({e.Dateien} Dateien, {e.Bloecke} Blöcke)");
                    if (e.Verloren.Count > 0) s.Append(". <strong>Verloren: ").Append(H(string.Join(", ", e.Verloren))).Append("</strong>");
                }
                s.Append("</p>");
                s.Append(pruefdienst.Laeuft ? "<p>Ein Prüflauf läuft gerade.</p>" : Formular(b, "/pruefen", "", "Jetzt prüfen"));
            }
            s.Append(Formular(b, "/pruefung",
                Feld("Prüfen alle … Tage (0 = nie)", $"<input name=\"intervall\" type=\"number\" min=\"0\" max=\"365\" value=\"{intervall.ToString(CultureInfo.InvariantCulture)}\">") +
                Feld("Laufwerksbuchstabe (Windows)", $"<input name=\"laufwerk\" size=\"3\" value=\"{H(laufwerk)}\" placeholder=\"W:\">"),
                "Speichern"));
            s.Append("<p>Ein Prüflauf liest alle Blöcke einmal, kostet also Übertragungsvolumen in Höhe des belegten Platzes.</p></section>");
        }

        private static string Formular(string basis, string aktion, string felder, string knopf) =>
            $"<form method=\"post\" action=\"{basis}{aktion}\">{felder}<button>{H(knopf)}</button></form>";

        private static string Feld(string bezeichnung, string eingabe) => $"<label>{H(bezeichnung)} {eingabe}</label>";

        private static string Versteckt(string name, string wert) => $"<input type=\"hidden\" name=\"{H(name)}\" value=\"{H(wert)}\">";

        private static readonly HtmlEncoder Kodierer = HtmlEncoder.Create(UnicodeRanges.All);

        private static string H(string text) => Kodierer.Encode(text ?? string.Empty);

        private static async Task Schreiben(HttpContext context, string titel, string inhalt)
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            if (HttpMethods.IsHead(context.Request.Method)) return;
            await context.Response.WriteAsync($@"<!DOCTYPE html>
<html lang=""de""><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width, initial-scale=1"">
<title>{H(titel)}</title>
<style>
body{{font-family:system-ui,sans-serif;max-width:60rem;margin:1rem auto;padding:0 1rem;color:#1d1d1f;background:#fafafa}}
h1{{font-size:1.5rem}} h2{{font-size:1.15rem;margin-top:0}}
section{{background:#fff;border:1px solid #ddd;border-radius:6px;padding:1rem;margin:1rem 0}}
label{{display:block;margin:.4rem 0}} input,select{{font:inherit;padding:.2rem}}
button{{font:inherit;padding:.3rem .8rem;margin:.3rem .3rem .3rem 0;cursor:pointer}}
table{{border-collapse:collapse;width:100%}} td,th{{border-bottom:1px solid #eee;padding:.3rem;text-align:left;vertical-align:top}}
.knoepfe form{{display:inline}} .ok{{color:#0a6b2d}} .fehler{{color:#b00020}}
.code{{font-family:monospace;font-size:1.3rem;letter-spacing:.05em;background:#f3f3f3;padding:1rem;word-break:break-word}}
@media (prefers-color-scheme: dark){{body{{background:#1b1b1d;color:#e8e8e8}} section{{background:#242427;border-color:#3a3a3d}} .code{{background:#2e2e31}} td,th{{border-color:#333}} .ok{{color:#5cd08a}} .fehler{{color:#ff6b81}}}}
</style></head><body><h1>WebRaid – Verwaltung</h1>
{inhalt}
</body></html>").ConfigureAwait(false);
        }

        #endregion
    }
}
