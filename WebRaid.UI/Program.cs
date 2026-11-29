using System;
using System.Linq;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebRaid.Node.Raid;
using WebRaid.WebDavServer;

namespace WebRaid.UI
{
    public class Program
    {
        /// <summary>
        /// Startet den Dienst. Zum Einrichten:
        /// <list type="bullet">
        /// <item><c>schluessel-anlegen</c>: neuen Hauptschlüssel erzeugen und den Wiederherstellungscode anzeigen</item>
        /// <item><c>schluessel-wiederherstellen CODE</c>: Schlüsseldatei aus dem Wiederherstellungscode neu anlegen</item>
        /// <item><c>passwort-hash</c>: Passwort abfragen und den Hash für <c>WebDav:Benutzer</c> ausgeben</item>
        /// <item><c>autostart-einrichten</c> / <c>autostart-entfernen</c>: unter Windows bei der Anmeldung starten</item>
        /// </list>
        /// </summary>
        public static int Main(string[] args)
        {
            var befehl = args.FirstOrDefault()?.ToLowerInvariant();
            if (befehl == "schluessel-anlegen" || befehl == "schluessel-wiederherstellen")
            {
                return Schluessel(befehl, args.Skip(1).ToArray());
            }
            if (befehl == "passwort-hash")
            {
                return PasswortHash();
            }
            if (befehl == "autostart-einrichten" || befehl == "autostart-entfernen")
            {
                return AutostartBefehl(befehl, args.Skip(1).ToArray());
            }

            if (args.Contains(Autostart.Hintergrund, StringComparer.OrdinalIgnoreCase))
            {
                args = args.Where(a => !string.Equals(a, Autostart.Hintergrund, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (OperatingSystem.IsWindows()) Autostart.KonsoleSchliessen();
            }

            CreateHostBuilder(args).Build().Run();
            return 0;
        }

        private static int Schluessel(string befehl, string[] rest)
        {
            var konfiguration = CreateHostBuilder(befehl == "schluessel-wiederherstellen" ? rest.Skip(1).ToArray() : rest).Build()
                .Services.GetRequiredService<IConfiguration>()
                .GetSection("RaidNode").Get<RaidKonfiguration>() ?? new RaidKonfiguration();
            try
            {
                if (befehl == "schluessel-anlegen")
                {
                    var code = Schluesseldatei.Anlegen(konfiguration.SchluesselPfad, konfiguration.SchutzErstellen());
                    Console.WriteLine($"Schlüsseldatei angelegt: {konfiguration.SchluesselPfad}");
                    Console.WriteLine();
                    Console.WriteLine("Wiederherstellungscode (ausdrucken und sicher aufbewahren, ohne ihn sind die Daten bei Verlust der Schlüsseldatei weg):");
                    Console.WriteLine();
                    Console.WriteLine("    " + code);
                    return 0;
                }

                if (rest.Length == 0)
                {
                    Console.Error.WriteLine("Aufruf: schluessel-wiederherstellen CODE");
                    return 2;
                }
                Schluesseldatei.Wiederherstellen(konfiguration.SchluesselPfad, rest[0], konfiguration.SchutzErstellen());
                Console.WriteLine($"Schlüsseldatei wiederhergestellt: {konfiguration.SchluesselPfad}");
                return 0;
            }
            catch (Exception e) when (e is System.IO.IOException || e is FormatException || e is InvalidOperationException || e is PlatformNotSupportedException)
            {
                Console.Error.WriteLine(e.Message);
                return 1;
            }
        }

        private static int AutostartBefehl(string befehl, string[] rest)
        {
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("Nur unter Windows; auf dem Pi/Linux als systemd-Dienst einrichten (siehe README)");
                return 2;
            }
            var name = (CreateHostBuilder(rest).Build().Services.GetRequiredService<IConfiguration>()
                .GetSection("RaidNode").Get<RaidKonfiguration>() ?? new RaidKonfiguration()).Name;
            if (befehl == "autostart-einrichten")
            {
                Console.WriteLine($"Startet ab der nächsten Anmeldung: {Autostart.Einrichten(name)}");
                return 0;
            }
            Console.WriteLine(Autostart.Entfernen(name) ? "Autostart entfernt" : "Kein Autostart eingerichtet");
            return 0;
        }

        private static int PasswortHash()
        {
            var passwort = PasswortLesen("Passwort: ");
            if (string.IsNullOrEmpty(passwort) || passwort != PasswortLesen("Wiederholen: "))
            {
                Console.Error.WriteLine("Leer oder nicht gleich");
                return 1;
            }
            Console.WriteLine(Passwort.Hashen(passwort));
            return 0;
        }

        private static string PasswortLesen(string frage)
        {
            Console.Error.Write(frage);
            if (Console.IsInputRedirected) return Console.ReadLine();

            var text = new StringBuilder();
            while (true)
            {
                var taste = Console.ReadKey(intercept: true);
                if (taste.Key == ConsoleKey.Enter) break;
                if (taste.Key == ConsoleKey.Backspace)
                {
                    if (text.Length > 0) text.Length--;
                }
                else if (!char.IsControl(taste.KeyChar))
                {
                    text.Append(taste.KeyChar);
                }
            }
            Console.Error.WriteLine();
            return text.ToString();
        }

        /// <summary>
        /// Läuft als Konsolenprogramm, als Windows-Dienst oder als systemd-Dienst (Pi); die Konfiguration wird immer neben
        /// dem Programm gesucht, egal aus welchem Ordner es gestartet wurde
        /// </summary>
        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .UseContentRoot(AppContext.BaseDirectory)
                .UseWindowsService(o => o.ServiceName = "WebRaid")
                .UseSystemd()
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();
                });
    }
}
