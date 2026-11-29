using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace WebRaid.UI
{
    /// <summary>
    /// Start bei der Windows-Anmeldung über den Run-Schlüssel des eigenen Kontos (keine Administratorrechte nötig).
    /// WebRaid läuft dann unter dem angemeldeten Konto: die DPAPI-Schlüsseldatei öffnet sich ohne Eingabe und das
    /// Laufwerk gehört zur Sitzung.
    /// </summary>
    internal static class Autostart
    {
        /// <summary>Schalter, mit dem WebRaid ohne Konsolenfenster läuft</summary>
        public const string Hintergrund = "--hintergrund";

        private const string RunSchluessel = @"Software\Microsoft\Windows\CurrentVersion\Run";

        private static string Eintrag(string raidName) => string.IsNullOrWhiteSpace(raidName) ? "WebRaid" : "WebRaid " + raidName;

        /// <summary>Trägt das laufende Programm für den Start bei der Anmeldung ein und gibt den Befehl zurück</summary>
        [SupportedOSPlatform("windows")]
        public static string Einrichten(string raidName)
        {
            var programm = Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt");
            var befehl = $"\"{programm}\" {Hintergrund}";
            using var run = Registry.CurrentUser.CreateSubKey(RunSchluessel, writable: true);
            run.SetValue(Eintrag(raidName), befehl, RegistryValueKind.String);
            return befehl;
        }

        /// <summary>Entfernt den Eintrag; <see langword="false"/> wenn keiner da war</summary>
        [SupportedOSPlatform("windows")]
        public static bool Entfernen(string raidName)
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunSchluessel, writable: true);
            if (run?.GetValue(Eintrag(raidName)) == null) return false;
            run.DeleteValue(Eintrag(raidName));
            return true;
        }

        /// <summary>Löst das Programm von seinem Konsolenfenster, damit beim Anmelden kein Fenster offen bleibt</summary>
        [SupportedOSPlatform("windows")]
        public static void KonsoleSchliessen() => FreeConsole();

        [DllImport("kernel32.dll")]
        private static extern bool FreeConsole();
    }
}
