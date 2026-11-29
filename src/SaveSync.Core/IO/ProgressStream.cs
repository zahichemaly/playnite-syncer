using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Core.IO
{
    /// <summary>
    /// Passes everything through to another stream and reports how many bytes have been read or written, so a
    /// store's upload or download can show progress without the store knowing. Leaves the inner stream open.
    /// </summary>
    internal sealed class ProgressStream : Stream
    {
        private readonly Stream inner;
        private readonly Action<long> report;
        private long counted;

        public ProgressStream(Stream inner, Action<long> report)
        {
            this.inner = inner;
            this.report = report;
        }

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set
            {
                inner.Position = value;
                counted = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Moved(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Moved(read);
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Moved(count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Moved(count);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var position = inner.Seek(offset, origin);
            counted = position;
            return position;
        }

        public override void SetLength(long value)
        {
            inner.SetLength(value);
            counted = Math.Min(counted, value);
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        private void Moved(int bytes)
        {
            if (bytes <= 0)
            {
                return;
            }

            // A store that starts over (a retry) seeks back, and the count follows it.
            counted = inner.CanSeek ? inner.Position : counted + bytes;
            report(counted);
        }
    }
}
