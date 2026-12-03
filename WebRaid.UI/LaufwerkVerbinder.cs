using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using WebRaid.Verwaltung;
using tmp.dotnet.Logging.Extensions.Interpolation;

namespace WebRaid.UI
{
    /// <summary>
    /// Verbindet unter Windows nach dem Start das Netzlaufwerk (<c>Laufwerk:Buchstabe</c>, z.B. <c>W:</c>), damit es
    /// nach der Anmeldung ohne Zutun da ist. Läuft WebRaid als Windows-Dienst, geht das nicht (Laufwerke gehören zur
    /// Anmeldesitzung); dann einmalig selbst mit <c>net use W: http://127.0.0.1:8765/ /persistent:yes</c> verbinden.
    /// </summary>
    public sealed class LaufwerkVerbinder : IHostedService
    {
        private readonly IHostApplicationLifetime lebenszeit;
        private readonly IServer server;
        private readonly ILogger<LaufwerkVerbinder> logger;
        private readonly string buchstabe;

        /// <summary>Liest den Laufwerksbuchstaben aus der Konfiguration</summary>
        public LaufwerkVerbinder(IHostApplicationLifetime lebenszeit, IServer server, IConfiguration konfiguration, RaidHalter halter,
            ILogger<LaufwerkVerbinder> logger)
        {
            this.lebenszeit = lebenszeit;
            this.server = server;
            this.logger = logger;
            buchstabe = (halter.Einstellungen.Laufwerk ?? konfiguration["Laufwerk:Buchstabe"])?.Trim().TrimEnd(':');
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(buchstabe)) return Task.CompletedTask;
            if (!OperatingSystem.IsWindows())
            {
                logger.Information($"Laufwerk:Buchstabe wird nur unter Windows verwendet");
                return Task.CompletedTask;
            }
            if (buchstabe.Length != 1 || !char.IsAsciiLetter(buchstabe[0]))
            {
                logger.Warning($"Laufwerk:Buchstabe '{buchstabe:=Buchstabe}' ist kein Laufwerksbuchstabe");
                return Task.CompletedTask;
            }
            if (WindowsServiceHelpers.IsWindowsService())
            {
                logger.Information($"Als Windows-Dienst kann WebRaid kein Laufwerk für die Anmeldesitzung verbinden; dafür einmalig 'net use {buchstabe:=Buchstabe}: <Adresse> /persistent:yes'");
                return Task.CompletedTask;
            }

            lebenszeit.ApplicationStarted.Register(() => _ = Task.Run(Verbinden, CancellationToken.None));
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private async Task Verbinden()
        {
            var adresse = server.Features.Get<IServerAddressesFeature>()?.Addresses
                .FirstOrDefault(a => a.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                                     a.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase));
            if (adresse == null)
            {
                logger.Warning($"Keine lokale http-Adresse gefunden, Laufwerk wird nicht verbunden");
                return;
            }

            var start = new ProcessStartInfo("net.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[] { "use", buchstabe + ":", adresse.TrimEnd('/') + "/", "/persistent:no" })
            {
                start.ArgumentList.Add(argument);
            }

            try
            {
                using var prozess = Process.Start(start)!;
                var fehler = await prozess.StandardError.ReadToEndAsync().ConfigureAwait(false);
                await prozess.WaitForExitAsync().ConfigureAwait(false);
                if (prozess.ExitCode == 0)
                {
                    logger.Information($"Laufwerk {buchstabe:=Buchstabe}: mit {adresse:=Adresse} verbunden");
                }
                else
                {
                    // z.B. Systemfehler 85: der Buchstabe ist schon belegt (oft noch von früher verbunden)
                    logger.Warning($"Laufwerk {buchstabe:=Buchstabe}: nicht verbunden: {fehler.Trim():=Fehler}");
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException)
            {
                logger.Warning(e, $"Laufwerk {buchstabe:=Buchstabe}: nicht verbunden");
            }
        }
    }
}
