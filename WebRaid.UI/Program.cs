using System;
using System.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebRaid.Node.Raid;

namespace WebRaid.UI
{
    public class Program
    {
        /// <summary>
        /// Startet den Dienst. Zum Einrichten:
        /// <list type="bullet">
        /// <item><c>schluessel-anlegen</c>: neuen Hauptschlüssel erzeugen und den Wiederherstellungscode anzeigen</item>
        /// <item><c>schluessel-wiederherstellen CODE</c>: Schlüsseldatei aus dem Wiederherstellungscode neu anlegen</item>
        /// </list>
        /// </summary>
        public static int Main(string[] args)
        {
            var befehl = args.FirstOrDefault()?.ToLowerInvariant();
            if (befehl == "schluessel-anlegen" || befehl == "schluessel-wiederherstellen")
            {
                return Schluessel(befehl, args.Skip(1).ToArray());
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

        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();
                });
    }
}
