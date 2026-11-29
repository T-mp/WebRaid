using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WebRaid.WebDavServer
{
    /// <summary>
    /// Passwort-Hashes für die Anmeldung am WebDAV-Zugang (PBKDF2-SHA256), damit in der Konfiguration kein Klartext steht.
    /// Format: <c>pbkdf2-sha256$Iterationen$Salz$Hash</c> (Salz und Hash Base64)
    /// </summary>
    public static class Passwort
    {
        private const string Kennung = "pbkdf2-sha256";
        private const int StandardIterationen = 600_000;

        /// <summary>Erzeugt einen Hash für <paramref name="passwort"/> mit zufälligem Salz</summary>
        public static string Hashen(string passwort, int iterationen = StandardIterationen)
        {
            ArgumentException.ThrowIfNullOrEmpty(passwort);
            var salz = RandomNumberGenerator.GetBytes(16);
            var hash = Ableiten(passwort, salz, iterationen);
            return string.Join('$', Kennung, iterationen.ToString(CultureInfo.InvariantCulture),
                Convert.ToBase64String(salz), Convert.ToBase64String(hash));
        }

        /// <summary>Prüft <paramref name="passwort"/> gegen einen mit <see cref="Hashen"/> erzeugten Hash</summary>
        public static bool Pruefen(string passwort, string gespeichert)
        {
            if (string.IsNullOrEmpty(passwort) || string.IsNullOrEmpty(gespeichert)) return false;
            var teile = gespeichert.Split('$');
            if (teile.Length != 4 || teile[0] != Kennung ||
                !int.TryParse(teile[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterationen) || iterationen < 1)
            {
                throw new FormatException("Passwort-Hash hat nicht das Format pbkdf2-sha256$Iterationen$Salz$Hash");
            }
            var salz = Convert.FromBase64String(teile[2]);
            var erwartet = Convert.FromBase64String(teile[3]);
            return CryptographicOperations.FixedTimeEquals(Ableiten(passwort, salz, iterationen, erwartet.Length), erwartet);
        }

        private static byte[] Ableiten(string passwort, byte[] salz, int iterationen, int laenge = 32) =>
            Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passwort), salz, iterationen, HashAlgorithmName.SHA256, laenge);
    }
}
