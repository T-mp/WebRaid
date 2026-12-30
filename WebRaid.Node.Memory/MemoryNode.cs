using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using WebRaid.Abstraction;
using WebRaid.Abstraction.Speicher;
using tmp.dotnet.Logging.Extensions.Interpolation;

namespace WebRaid.Node.Memory
{
    public class MemoryNode : IRawNode
    {
        private readonly ILogger<MemoryNode> logger;
        internal readonly Dictionary<string, Stream> Speicher = new Dictionary<string, Stream>();

        public MemoryNode(IConfiguration name, ILogger<MemoryNode> logger)
        {
            this.logger = logger;
            Name = name["Name"];

            logger.Debug($"New LokalNode({Name})");
        }

        public string Name { get; }
        public async Task<Stream> Get(string adresse)
        {
            logger.Debug($"Get({adresse})");
            Adresse.Pruefen(adresse);
            if (Speicher.ContainsKey(adresse))
            {
                var stream = Speicher[adresse];
                stream.Position = 0;
                return await Task.FromResult(stream);
            }

            logger.Warning($"'{adresse}' nicht gefunden!");
            return null;
        }

        public async Task<bool> Write(string adresse, Stream input)
        {
            logger.Debug($"Write({adresse})");
            Adresse.Pruefen(adresse);
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (!Speicher.ContainsKey(adresse))
            {
                logger.Trace($"Write:Stream wird angelegt");
                Speicher[adresse] = new MemoryStream();
            }

            Speicher[adresse].SetLength(0);
            await input.CopyToAsync(Speicher[adresse])
                .ConfigureAwait(false);

            return true;
        }

        public Task<bool> Del(string adresse)
        {
            logger.Debug($"Del({adresse})");
            Adresse.Pruefen(adresse);
            if (Speicher.ContainsKey(adresse))
            {
                Speicher.Remove(adresse);
                return Task.FromResult(true);
            }

            logger.Warning($"'{adresse}' nicht gefunden!");
            return Task.FromResult(false);
        }
    }
}
