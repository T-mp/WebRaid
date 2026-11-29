using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using WebRaid.Abstraction.Speicher;

namespace WebRaid.WebDavServer.Tests
{
    internal sealed class TestKnoten : IRawNode
    {
        private readonly ConcurrentDictionary<string, byte[]> inhalt = new ConcurrentDictionary<string, byte[]>();

        public TestKnoten(string name) => Name = name;

        public string Name { get; }

        public Task<Stream> Get(string adresse) =>
            Task.FromResult<Stream>(inhalt.TryGetValue(adresse, out var daten) ? new MemoryStream(daten, false) : null);

        public async Task<bool> Write(string adresse, Stream input)
        {
            using var kopie = new MemoryStream();
            await input.CopyToAsync(kopie);
            inhalt[adresse] = kopie.ToArray();
            return true;
        }

        public Task<bool> Del(string adresse) => Task.FromResult(inhalt.TryRemove(adresse, out _));
    }
}
