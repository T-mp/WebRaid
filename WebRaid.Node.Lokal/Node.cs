using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WebRaid.Abstraction.Speicher;
using tmp.dotnet.Logging.Extensions.Interpolation;

namespace WebRaid.Node.Lokal
{
    /// <summary>
    /// Ein einfacher Speicherknoten der die Dateien in einem lokalen Dateisystem ablegt
    /// </summary>
    public class Node : IRawNode
    {
        private readonly ILogger<Node> logger;

        /// <summary>
        /// Erstellt einen lokalen Speicherknoten
        /// </summary>
        /// <param name="pfad">Pfad im lokalen Dateisystem</param>
        /// <param name="logger">Logger, um dem Speicherknoten auf die Finger schauen zu können ;-)</param>
        public Node(IConfiguration pfad, ILogger<Node> logger)
        {
            this.logger = logger;
            Name = pfad["Name"];
            this.pfad = pfad["Pfad"];

            logger.Debug($"New Node({Name})");
        }

        private readonly string pfad;

        /// <inheritdoc />
        public string Name { get; }

        /// <inheritdoc />
        public async Task<Stream> Get(string adresse)
        {
            logger.Debug($"Get({adresse})");
            Adresse.Pruefen(adresse);
            var path = Path.Combine(pfad, adresse);
            if (File.Exists(path))
            {
                return await Task.FromResult(File.OpenRead(path));
            }

            logger.Warning($"'{adresse}' nicht gefunden!");
            return null;
        }

        /// <inheritdoc />
        public async Task<bool> Write(string adresse, Stream input)
        {
            logger.Debug($"Write({adresse})");
            Adresse.Pruefen(adresse);
            if (input == null) throw new ArgumentNullException(nameof(input));
            var path = Path.Combine(pfad, adresse);
            var ordner = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(ordner)) throw new DirectoryNotFoundException($"Pfad:'{path}' konnte nicht verarbeitet werden");
            logger.Trace($"Write:path='{path}'");
            if (!Directory.Exists(ordner))
            {
                logger.Trace($"Write:ordner='{ordner}' wird angelegt.");
                Directory.CreateDirectory(ordner);
            }
            using (var outputStream = File.Create(path))
            {
                await input.CopyToAsync(outputStream)
                      .ConfigureAwait(false);
                outputStream.Close();
            }

            return true;
        }

        /// <inheritdoc />
        public Task<bool> Del(string adresse)
        {
            logger.Debug($"Del({adresse})");
            Adresse.Pruefen(adresse);
            var path = Path.Combine(pfad, adresse);
            if (File.Exists(path))
            {
                File.Delete(path);
                return Task.FromResult(true);
            }

            logger.Warning($"'{adresse}' nicht gefunden!");
            return Task.FromResult(false);
        }
    }
}