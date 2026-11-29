using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WebRaid.Node.Raid
{
    /// <summary>
    /// Liest eine Datei segmentweise, erst wenn die Daten gebraucht werden; Springen ist erlaubt
    /// </summary>
    internal sealed class SegmentLeseStream : Stream
    {
        private readonly long laenge;
        private readonly long[] anfang;
        private readonly Func<int, Task<byte[]>> laden;
        private int aktuellesSegment = -1;
        private byte[] aktuell;
        private long position;

        /// <param name="laenge">Gesamtlänge des Klartexts</param>
        /// <param name="segmentLaengen">Klartextlänge je Segment</param>
        /// <param name="laden">Liefert den Klartext eines Segments</param>
        public SegmentLeseStream(long laenge, int[] segmentLaengen, Func<int, Task<byte[]>> laden)
        {
            this.laenge = laenge;
            this.laden = laden;
            anfang = new long[segmentLaengen.Length + 1];
            for (var i = 0; i < segmentLaengen.Length; i++) anfang[i + 1] = anfang[i] + segmentLaengen[i];
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => laenge;

        public override long Position
        {
            get => position;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (position >= laenge || buffer.Length == 0) return 0;

            var segment = Array.BinarySearch(anfang, position);
            if (segment < 0) segment = ~segment - 1;
            if (segment != aktuellesSegment)
            {
                cancellationToken.ThrowIfCancellationRequested();
                aktuell = await laden(segment).ConfigureAwait(false);
                aktuellesSegment = segment;
            }

            var versatz = (int)(position - anfang[segment]);
            var anzahl = Math.Min(buffer.Length, aktuell.Length - versatz);
            aktuell.AsSpan(versatz, anzahl).CopyTo(buffer.Span);
            position += anzahl;
            return anzahl;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                SeekOrigin.End => laenge + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
